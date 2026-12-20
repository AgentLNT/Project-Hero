using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Determinism;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Snapshots;

namespace ProjectHero.Logic.AI
{
    public enum AiPolicyKind { Legacy = 0, SustainedOffense = 1, SeekInterrupt = 2, CautiousDefense = 3 }
    /// <summary>A legal reply proves this attack cannot win. The upper bound is not a final score.</summary>
    public sealed record AiDefenseCutoff(string ReplyKey, long ScoreUpperBound, long BestCompletedScore);

    public sealed record AiCandidateEvaluation(string Key, ActionType Type, bool IsReaction, long? Score,
        string RejectionCode, string Reason, long? DamageDeltaQ10, long? IncomingDeltaQ10, long? PositionProgress,
        int? InterruptedThreats, int? Clashes, int Cost, long StartTick, long ImpactTick, long EndTick, long HorizonTick, bool Chosen = false,
        AiForecastCoverage Coverage = AiForecastCoverage.Unspecified, long ObservedThroughTick = -1, long RequiredThroughTick = 0)
    {
        public long? NoDefenseScore { get; init; }
        public long? NoDefenseDamageDeltaQ10 { get; init; }
        public AiDefenseCutoff DefenseCutoff { get; init; }
        public string WorstDefenseKey { get; init; }
        public IReadOnlyList<AiDefenseEvaluation> DefenseResponses { get; init; } = Array.Empty<AiDefenseEvaluation>();
        public string SampleGroup { get; init; }
        public long ProbabilityBeforeQ32 { get; init; }
        public long ProbabilityAfterQ32 { get; init; }
        public bool Sampled { get; init; }
        public long DamageUtility { get; init; }
        public long HealthUtility { get; init; }
        public long ResourceUtility { get; init; }
        public long SurvivalUtility { get; init; }
        public long OverkillQ10 { get; init; }
        public int ActorHealthQ10 { get; init; }
        public long ActorMaximumHealthQ10 { get; init; }
        public int AvailableResource { get; init; }
        public long ResourceResetTick { get; init; }
        public IReadOnlyList<AiTargetDefense> TargetDefenses { get; init; } = Array.Empty<AiTargetDefense>();
        public string PlanKind { get; init; }
        public string FollowUpSpecId { get; init; }
        public long FollowUpTargetId { get; init; }
        public long FirstStepEndTick { get; init; }
        public long FollowUpRequestTick { get; init; } = -1;
        public long FollowUpStartTick { get; init; } = -1;
        public long PressureUtility { get; init; }
        public long ApproachUtility { get; init; }
        public bool IntentEligible { get; init; } = true;
        public long BridgePlanId { get; init; }
        public long? OrdinaryEvasionScoreCap { get; init; }
    }

    public sealed record AiDefenseEvaluation(string Key, string Defender, long SubmittedAfterTick, ActionType Type,
        long? Score, long? DamageDeltaQ10, string RejectionCode, AiForecastCoverage Coverage, long RequiredThroughTick);

    /// <summary>Versioned public-world utility; opt-in attacks also compare bounded single-defense replies.</summary>
    public static class AiTacticalPolicy
    {
        public const string Version = "tactical-public-kernel-v4";
        public const int OrdinaryThinkInterval = 6;

        public static AiDecision Decide(AiDecisionContext context, ulong seed, AiPolicyKind policy)
        {
            if (context.ForecastSettings?.Sampling != null) return AiPressurePolicy.Decide(context, seed, policy);
            if (policy == AiPolicyKind.Legacy) return AiDecisionFunction.Decide(context, seed);
            if (!Enum.IsDefined(typeof(AiPolicyKind), policy)) throw new ArgumentOutOfRangeException(nameof(policy));
            var rng = new DeterministicRng(AiDecisionFunction.DeriveSeed(seed, context.ControllerId.Value, context.Snapshot.Tick));
            var evaluations = new List<AiCandidateEvaluation>();
            CommandRequest selected = null;
            var reactions = AiTacticalCandidateBuilder.Reactions(context);
            bool ordinaryDue = context.HasSubmissionWindow && context.Snapshot.Tick % OrdinaryThinkInterval == 0;
            var ordinary = ordinaryDue ? AiTacticalCandidateBuilder.Ordinary(context) : Array.Empty<AiTacticalCandidate>();
            if (reactions.Count == 0 && ordinary.Count == 0)
                return Finish(!context.HasSubmissionWindow ? "WAIT_NO_OWN_WINDOW" : !ordinaryDue ? "WAIT_ORDINARY_CADENCE" : "WAIT_LANE_COMMITTED");
            if (context.ForecastFactory == null) return Finish("FORECAST_UNAVAILABLE");
            using var forecast = context.ForecastFactory(context.Snapshot);
            Dictionary<string, AiCandidateEvaluation> prepared = null;
            Dictionary<IReadOnlyList<AiDefenseForecast>, (AiActionForecast Attack, AiCandidateEvaluation Value)> scored = null;
            AiActionForecast baseline = null;
            ScoreBasis basis = null;
            var choice = Choose(reactions);
            if (choice.candidate != null && (context.ForecastSettings?.RequireSubmissionPreflight != true || choice.score > 0))
            {
                Select(choice.candidate, choice.score.HasValue ? "SELECTED_MAX_SCORE_STABLE_KEY" : "SELECTED_ADMITTED_WITHOUT_SCORE");
                return Finish(null);
            }
            if (!context.HasSubmissionWindow) return Finish("WAIT_NO_OWN_WINDOW");
            if (context.Snapshot.Tick % OrdinaryThinkInterval != 0) return Finish("WAIT_ORDINARY_CADENCE");
            var candidates = new List<AiTacticalCandidate>(ordinary);
            var previews = new Dictionary<string, AiActionForecast>(StringComparer.Ordinal);
            var world = forecast as AiForecastWorld;
            bool fast = world?.UseFastForecast == true && context.ForecastSettings?.ConsiderDefenses == true;
            DefenseSearch search = null;
            if (fast && ordinary.Count != 0)
            {
                prepared = new Dictionary<string, AiCandidateEvaluation>(ordinary.Count, StringComparer.Ordinal);
                if (context.PruneDominatedAttacks)
                {
                    baseline ??= forecast.Evaluate(null, context.ForecastSettings);
                    basis ??= new ScoreBasis(context, baseline);
                    search = new DefenseSearch(context, policy, baseline, basis);
                }
            }

            // Stable partition for evaluation only. Choose still breaks ties in the original key order.
            var order = search == null ? ordinary : ordinary.OrderBy(c => c.Type == ActionType.Attack).ToArray();
            foreach (var candidate in order)
            {
                AiActionForecast preview;
                IReadOnlyList<AiDefenseForecast> replies = null;
                AiDefenseCutoff cutoff = null;
                if (fast && candidate.Type == ActionType.Attack)
                    (preview, replies, cutoff) = world.EvaluateOrdinaryAttack(candidate, context.ForecastSettings, search);
                else
                    preview = forecast.Evaluate(candidate.Request, context.ForecastSettings);

                previews.Add(candidate.Key, preview);
                candidates.AddRange(AiTacticalCandidateBuilder.Aligned(context, candidate, preview));
                if (prepared == null) continue;
                var value = Score(candidate, preview, replies, cutoff);
                prepared.Add(candidate.Key, value);
                search?.Observe(value);
            }
            choice = Choose(candidates, previews);
            string selectionReason = choice.score.HasValue ? "SELECTED_MAX_SCORE_STABLE_KEY" : "SELECTED_ADMITTED_WITHOUT_SCORE";
            if (!(choice.score > 0) && context.ForecastSettings?.ApproachWhenUnthreatened == true)
            {
                var approach = AiApproachPolicy.Choose(context, candidates, evaluations, previews);
                if (approach.Candidate != null)
                {
                    Select(approach.Candidate, AiApproachPolicy.SelectedReason);
                    return Finish(null);
                }
            }
            if (choice.candidate != null) Select(choice.candidate, selectionReason);
            return Finish(selected == null ? "WAIT_NO_ADMITTED_ACTION" : null);

            (AiTacticalCandidate candidate, long? score) Choose(IReadOnlyList<AiTacticalCandidate> candidates,
                Dictionary<string, AiActionForecast> cached = null)
            {
                AiTacticalCandidate best = null, admitted = null;
                long? bestScore = null;
                foreach (var candidate in candidates.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    var preview = cached != null && cached.TryGetValue(candidate.Key, out var value) ? value : forecast.Evaluate(candidate.Request, context.ForecastSettings);
                    var evaluation = prepared != null && prepared.TryGetValue(candidate.Key, out var prior)
                        ? prior : Score(candidate, preview, null, null);
                    evaluations.Add(evaluation);
                    if (evaluation.RejectionCode != null) continue;
                    if (evaluation.Score is long score && (!bestScore.HasValue || score > bestScore.Value))
                    {
                        best = candidate;
                        bestScore = score;
                    }
                    if (preview.HasAdmittedPlan) admitted ??= candidate;
                }
                return (best ?? admitted, bestScore);
            }

            AiCandidateEvaluation Score(AiTacticalCandidate candidate, AiActionForecast preview,
                IReadOnlyList<AiDefenseForecast> replies, AiDefenseCutoff cutoff)
            {
                if (preview.RejectionCode == null && baseline == null) baseline = forecast.Evaluate(null, context.ForecastSettings);
                if (baseline != null && forecast is AiForecastWorld { UseFastForecast: true })
                    basis ??= new ScoreBasis(context, baseline);
                var value = EvaluateCore(context, policy, candidate, baseline ?? preview, preview, basis);
                if (context.ForecastSettings?.ConsiderDefenses != true || candidate.Type != ActionType.Attack || !value.Score.HasValue)
                    return value;

                // Only area attacks can share the exact attack and nonempty reply array.
                bool reusable = replies != null && replies.Count != 0;
                if (reusable)
                {
                    scored ??= new();
                    if (scored.TryGetValue(replies, out var prior) && ReferenceEquals(prior.Attack, preview)
                        && prior.Value.Cost == candidate.Cost && prior.Value.IsReaction == candidate.IsReaction)
                        return prior.Value with { Key = candidate.Key };
                }

                value = value with { NoDefenseScore = value.Score, NoDefenseDamageDeltaQ10 = value.DamageDeltaQ10 };
                value = WithDefenses(context, policy, candidate, baseline, value, forecast, replies, basis);
                if (cutoff != null)
                    value = value with { Score = null, WorstDefenseKey = null, DefenseCutoff = cutoff,
                        Coverage = AiForecastCoverage.Unspecified, Reason = "DEFENSE_BOUND_CUTOFF" };
                if (reusable) scored[replies] = (preview, value);
                return value;
            }

            void Select(AiTacticalCandidate candidate, string reason)
            {
                selected = candidate.Request;
                int i = evaluations.FindIndex(e => e.Key == candidate.Key);
                evaluations[i] = evaluations[i] with { Chosen = true, Reason = reason };
            }

            AiDecision Finish(string waitReason) => new AiDecision(selected, Array.Empty<AiCandidate>(), Array.Empty<AiReactionOptionView>(),
                rng.CaptureSnapshot(), evaluations.Count(e => !e.IsReaction), evaluations.Count(e => e.IsReaction), waitReason, context.Snapshot.Tick)
                { Policy = policy, Evaluations = evaluations.AsReadOnly() };
        }

        // Scoped to one ordinary selection. Only fully evaluated actions can raise the incumbent.
        internal sealed class DefenseSearch
        {
            private readonly AiDecisionContext _context;
            private readonly AiPolicyKind _policy;
            private readonly AiActionForecast _baseline;
            private readonly ScoreBasis _basis;
            private long? _best;
            private bool _approachExcluded;

            internal DefenseSearch(AiDecisionContext context, AiPolicyKind policy, AiActionForecast baseline, ScoreBasis basis)
            {
                _context = context;
                _policy = policy;
                _baseline = baseline;
                _basis = basis;
                _approachExcluded = context.ForecastSettings?.ApproachWhenUnthreatened != true;
            }

            internal bool CanPrune => _best.HasValue && (_best.Value > 0 || _approachExcluded);

            internal void Observe(AiCandidateEvaluation value)
            {
                if (value.RejectionCode != null || value.DefenseCutoff != null) return;
                // AiApproachPolicy cannot choose a move once an admitted attack can deal damage.
                if (value.Type == ActionType.Attack && value.NoDefenseDamageDeltaQ10 > 0) _approachExcluded = true;
                if (value.Coverage == AiForecastCoverage.Complete && value.Score is long score
                    && (!_best.HasValue || score > _best.Value)) _best = score;
            }

            internal AiDefenseCutoff Check(AiTacticalCandidate candidate, string replyKey, AiActionForecast outcome)
            {
                if (!CanPrune || outcome.RejectionCode != null || outcome.Coverage != AiForecastCoverage.Complete) return null;
                var reply = EvaluateCore(_context, _policy, candidate, _baseline, outcome, _basis);
                // Additional replies can only decrease the minimum. Never discard a possible tie.
                return reply.Score is long upper && upper < _best.Value
                    ? new AiDefenseCutoff(replyKey, upper, _best.Value) : null;
            }
        }

        private static AiCandidateEvaluation WithDefenses(AiDecisionContext context, AiPolicyKind policy,
            AiTacticalCandidate candidate, AiActionForecast baseline, AiCandidateEvaluation original, IAiForecast forecast,
            IReadOnlyList<AiDefenseForecast> collected, ScoreBasis basis)
        {
            if (!(forecast is IAiDefenseForecast defenses))
                return original with { Score = null, Reason = "DEFENSE_FORECAST_UNAVAILABLE" };
            var diagnostics = new List<AiDefenseEvaluation>();
            var worst = original; string worstKey = null;
            bool uncovered = false; long required = original.RequiredThroughTick;
            foreach (var reply in collected ?? defenses.EvaluateDefenses(candidate.Request, context.ForecastSettings))
            {
                var evaluation = EvaluateCore(context, policy, candidate, baseline, reply.Outcome, basis);
                var type = reply.Request.Payload is ReactionCommandPayload reaction
                    ? (reaction.ReactionKind == ReactionCommandKind.Block ? ActionType.Block : ActionType.Dodge) : ActionType.Guard;
                diagnostics.Add(new AiDefenseEvaluation(reply.Key, reply.Defender.Value, reply.SubmittedAfterTick, type,
                    evaluation.Score, evaluation.DamageDeltaQ10, evaluation.RejectionCode, evaluation.Coverage, evaluation.RequiredThroughTick));
                if (evaluation.RejectionCode != null) continue;
                required = Math.Max(required, evaluation.RequiredThroughTick);
                if (evaluation.Coverage != AiForecastCoverage.Complete)
                { uncovered = true; continue; }
                if (evaluation.Score < worst.Score) { worst = evaluation; worstKey = reply.Key; }
            }
            return worst with { NoDefenseScore = original.Score, NoDefenseDamageDeltaQ10 = original.DamageDeltaQ10,
                WorstDefenseKey = worstKey, DefenseResponses = diagnostics.AsReadOnly(),
                Score = uncovered ? null : worst.Score, Coverage = uncovered ? AiForecastCoverage.Uncovered : worst.Coverage,
                RequiredThroughTick = required, Reason = uncovered ? "DEFENSE_OUTCOME_NOT_COVERED" : worst.Reason };
        }

        // One decision has a fixed faction resolver and no-action baseline. Cache indices only
        // while the projection still contains the same units in the same order.
        internal sealed class ScoreBasis
        {
            private readonly AiActionForecast _baseline;
            private readonly UnitRelation[] _relations;
            private readonly int[] _owners;
            private readonly int[][] _enemies;
            private readonly long _distance;

            internal ScoreBasis(AiDecisionContext context, AiActionForecast baseline)
            {
                _baseline = baseline;
                var units = baseline.Units;
                _relations = new UnitRelation[units.Count];
                Array.Fill(_relations, UnitRelation.Neutral);
                _owners = new int[context.ControlledUnits.Count];
                _enemies = new int[_owners.Length][];
                for (int i = 0; i < _owners.Length; i++)
                {
                    var owner = context.ControlledUnits[i];
                    _owners[i] = -1;
                    var enemies = new List<int>();
                    for (int j = 0; j < units.Count; j++)
                    {
                        var target = new UnitId(units[j].UnitId);
                        if (target == owner) _owners[i] = j;
                        var relation = context.Snapshot.Classify(owner, target);
                        if (relation == UnitRelation.Hostile)
                        {
                            _relations[j] = UnitRelation.Hostile;
                            enemies.Add(j);
                        }
                        else if (_relations[j] != UnitRelation.Hostile &&
                            (relation == UnitRelation.Self || relation == UnitRelation.Allied))
                            _relations[j] = UnitRelation.Allied;
                    }
                    _enemies[i] = enemies.ToArray();
                }
                _distance = Distance(units);
            }

            internal bool TryCompare(AiActionForecast baseline, IReadOnlyList<UnitSnapshot> units,
                out long damage, out long incoming, out long progress)
            {
                damage = incoming = progress = 0;
                if (!ReferenceEquals(_baseline, baseline) || baseline.Units.Count != units.Count) return false;
                for (int i = 0; i < units.Count; i++)
                    if (units[i].UnitId != baseline.Units[i].UnitId) return false;
                for (int i = 0; i < units.Count; i++)
                {
                    long delta = baseline.Units[i].HealthQ10 - units[i].HealthQ10;
                    if (_relations[i] == UnitRelation.Hostile) damage += delta;
                    else if (_relations[i] == UnitRelation.Allied) incoming += delta;
                }
                progress = _distance - Distance(units);
                return true;
            }

            private long Distance(IReadOnlyList<UnitSnapshot> units)
            {
                long sum = 0;
                for (int i = 0; i < _owners.Length; i++)
                {
                    if (_owners[i] < 0) continue;
                    var own = units[_owners[i]];
                    if (!own.IsAlive) continue;
                    long min = long.MaxValue;
                    foreach (int index in _enemies[i])
                    {
                        var enemy = units[index];
                        if (enemy.IsAlive)
                            min = Math.Min(min, Math.Abs((long)enemy.X - own.X) + Math.Abs((long)enemy.Y - own.Y));
                    }
                    if (min != long.MaxValue) sum += min;
                }
                return sum;
            }
        }

        public static AiCandidateEvaluation Evaluate(AiDecisionContext context, AiPolicyKind policy, AiTacticalCandidate candidate,
            AiActionForecast baseline, AiActionForecast outcome)
            => EvaluateCore(context, policy, candidate, baseline, outcome, null);

        private static AiCandidateEvaluation EvaluateCore(AiDecisionContext context, AiPolicyKind policy,
            AiTacticalCandidate candidate, AiActionForecast baseline, AiActionForecast outcome, ScoreBasis basis)
        {
            if (context.ForecastSettings != null)
            {
                if (outcome.RejectionCode == null && baseline.HorizonTick != outcome.HorizonTick)
                    throw new LogicDefinitionException("AI_FORECAST_BASELINE_HORIZON_MISMATCH");
                if (outcome.RejectionCode != null || outcome.Coverage != AiForecastCoverage.Complete)
                    return new AiCandidateEvaluation(candidate.Key, candidate.Type, candidate.IsReaction, null,
                        outcome.RejectionCode, outcome.RejectionCode == null ? "OUTCOME_NOT_COVERED" : "REJECTED_BY_LOGIC_PREVIEW",
                        null, null, null, null, null, candidate.Cost, outcome.PlanStartTick, outcome.PlanImpactTick, outcome.PlanEndTick,
                        outcome.HorizonTick, Coverage: outcome.Coverage, ObservedThroughTick: outcome.ObservedThroughTick,
                        RequiredThroughTick: outcome.RequiredThroughTick);
            }
            long damage = 0, incoming = 0, progress = 0;
            int interrupts = outcome.InterruptedThreats - baseline.InterruptedThreats, clashes = outcome.Clashes - baseline.Clashes;
            if (outcome.RejectionCode == null && (basis == null ||
                !basis.TryCompare(baseline, outcome.Units, out damage, out incoming, out progress)))
            {
                foreach (var unit in baseline.Units)
                {
                    var after = outcome.Units.FirstOrDefault(u => u.UnitId == unit.UnitId);
                    long difference = context.ForecastSettings?.Sampling != null
                        ? Math.Max(0, unit.HealthQ10) - Math.Max(0, after?.HealthQ10 ?? 0)
                        : unit.HealthQ10 - (after?.HealthQ10 ?? 0);
                    if (context.ControlledUnits.Any(id => context.Snapshot.Classify(id, new UnitId(unit.UnitId)) == UnitRelation.Hostile)) damage += difference;
                    else if (context.ControlledUnits.Any(id => context.Snapshot.Classify(id, new UnitId(unit.UnitId)) == UnitRelation.Self
                        || context.Snapshot.Classify(id, new UnitId(unit.UnitId)) == UnitRelation.Allied)) incoming += difference;
                }
                progress = Distance(baseline.Units) - Distance(outcome.Units);
            }
            long duration = Math.Max(0, outcome.PlanEndTick - context.NextTick);
            long latency = outcome.FirstHostileDamageTick < 0 ? 0 : outcome.FirstHostileDamageTick - context.Snapshot.Tick;
            var weights = AiUtilityProfile.For(policy);
            long score = damage * weights.Damage - incoming * weights.Incoming + progress * weights.Position
                + interrupts * weights.Interrupt + clashes * weights.Clash;
            if (context.ForecastSettings?.ValueScalarControl == true && context.Snapshot.Definition.Rules.ScalarImpact != null)
                score += (long)(outcome.ScalarInterruptions - baseline.ScalarInterruptions - interrupts) * weights.Interrupt
                    + (long)(outcome.KnockdownWindowTicks - baseline.KnockdownWindowTicks) * weights.Duration;
            int resourceScale = context.Snapshot.Definition.AdrenalineRules.UseCombatValuesV05 ? CombatValuesV05.ResourceUnitsPerPoint : 1;
            score -= duration * weights.Duration + (long)candidate.Cost * weights.Resource / resourceScale + (damage > 0 ? latency : 0);
            return new AiCandidateEvaluation(candidate.Key, candidate.Type, candidate.IsReaction, score, outcome.RejectionCode,
                outcome.RejectionCode != null ? "REJECTED_BY_LOGIC_PREVIEW" : "LOWER_SCORE_OR_STABLE_TIE",
                damage, incoming, progress, interrupts, clashes, candidate.Cost, outcome.PlanStartTick, outcome.PlanImpactTick, outcome.PlanEndTick, outcome.HorizonTick,
                Coverage: outcome.Coverage, ObservedThroughTick: outcome.ObservedThroughTick, RequiredThroughTick: outcome.RequiredThroughTick);

            long Distance(IReadOnlyList<UnitSnapshot> units)
            {
                long sum = 0;
                foreach (var id in context.ControlledUnits)
                {
                    var own = units.FirstOrDefault(u => u.UnitId == id.Value && u.IsAlive);
                    if (own == null) continue;
                    sum += units.Where(u => u.IsAlive && context.Snapshot.Classify(id, new UnitId(u.UnitId)) == UnitRelation.Hostile)
                        .Select(u => Math.Abs((long)u.X - own.X) + Math.Abs((long)u.Y - own.Y)).DefaultIfEmpty(0).Min();
                }
                return sum;
            }
        }
    }
}
