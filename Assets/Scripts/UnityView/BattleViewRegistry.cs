using System;
using System.Collections.Generic;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Snapshots;
using UnityEngine;

namespace ProjectHero.UnityView
{
    public sealed class BattleViewRegistry : MonoBehaviour, IBattleViewConsumer, IBattleViewLifetimeConsumer
    {
        // Serialized for the legacy comparison scene. Authored rosters supply views through the seed.
        [SerializeField, HideInInspector]
        private CombatUnitView[] _views = Array.Empty<CombatUnitView>();
        private readonly Dictionary<long, CombatUnitView> _byUnit = new Dictionary<long, CombatUnitView>();
        private readonly List<CombatUnitView> _createdViews = new List<CombatUnitView>();
        private GridView _grid;
        private BattleSimulationSeed _seed;
        public CombatFeedbackMapper Feedback { get; } = new CombatFeedbackMapper();
        public bool TryGetView(long unitId, out CombatUnitView view) => _byUnit.TryGetValue(unitId, out view);
        public void Configure(CombatUnitView[] views) => _views = views ?? Array.Empty<CombatUnitView>();
        public void SetPresentationPaused(bool paused)
        { foreach (var view in _byUnit.Values) if (view != null) view.SetPresentationPaused(paused); }
        public void ReleaseVisuals()
        {
            foreach (var view in _byUnit.Values) if (view != null) view.Unbind();
            foreach (var view in _createdViews)
                if (view != null)
                {
                    view.gameObject.SetActive(false);
                    Destroy(view.gameObject);
                }
            _createdViews.Clear();
            _grid = null;
            _seed = null;
            _byUnit.Clear(); Feedback.Reset();
        }

        public void Bind(BattleInitializationResult mapping, LogicSnapshot snapshot)
            => Bind(mapping, snapshot, null, null);

        internal void Bind(BattleInitializationResult mapping, LogicSnapshot snapshot,
            GridView grid, BattleSimulationSeed seed)
        {
            _grid = grid;
            _seed = seed;
            var pending = new Dictionary<long, CombatUnitView>();
            var registeredViews = new HashSet<CombatUnitView>();
            if (seed != null)
                foreach (var entry in seed.SceneUnitViews)
                    RegisterSceneView(entry.Key, entry.Value);
            foreach (var view in _views)
                RegisterSceneView(new EncounterSlotId(view == null ? null : view.EncounterSlotId), view);
            var slotsByUnit = new Dictionary<long, EncounterSlotId>();
            foreach (var slot in mapping.SlotToUnitId) slotsByUnit.Add(slot.Value.Value, slot.Key);
            foreach (var unit in snapshot.Units)
            {
                if (pending.ContainsKey(unit.UnitId)) continue;
                if (TryGetVisualPrefab(unit, out var prefab))
                    pending.Add(unit.UnitId, CreatePrefabView(unit, prefab));
                else if (unit.Traits.IsCombatant)
                    throw new LogicDefinitionException("VIEW_SLOT_SET_INCOMPLETE", unit.DefinitionId);
            }
            _byUnit.Clear();
            foreach (var item in pending) _byUnit.Add(item.Key, item.Value);
            foreach (var unit in snapshot.Units)
                if (pending.TryGetValue(unit.UnitId, out var view))
                {
                    var slot = slotsByUnit[unit.UnitId];
                    if (!mapping.SlotToFaction.TryGetValue(slot, out var faction))
                        throw new LogicDefinitionException("VIEW_SLOT_BINDING_INVALID", slot.Value);
                    bool created = _createdViews.Contains(view);
                    if (!created && !unit.Traits.IsCombatant && grid != null && seed != null)
                    {
                        var model = view.GetComponentInChildren<FootprintModelView>(true);
                        if (model != null)
                        {
                            view.Configure(slot.Value, grid);
                            view.ConfigureBody(model.transform, null);
                            var definition = seed.Definition.FindUnit(new UnitDefinitionId(unit.DefinitionId));
                            view.ConfigureFootprintModel(model, seed.Definition.FindVolume(definition.VolumeSpecId));
                        }
                    }
                    view.Bind(new UnitId(unit.UnitId), faction, unit);
                    if (created || !unit.Traits.IsCombatant) view.ApplySnapshot(unit);
                }
            Feedback.Reset();

            void RegisterSceneView(EncounterSlotId slot, CombatUnitView view)
            {
                if (view == null || !mapping.SlotToUnitId.TryGetValue(slot, out var unit))
                    throw new LogicDefinitionException("VIEW_SLOT_MISSING", slot.Value ?? "<null>");
                if (pending.ContainsKey(unit.Value))
                    throw new LogicDefinitionException("VIEW_SLOT_DUPLICATE", slot.Value);
                if (!registeredViews.Add(view))
                    throw new LogicDefinitionException("VIEW_SCENE_REFERENCE_DUPLICATE", slot.Value + "|" + view.name);
                pending.Add(unit.Value, view);
            }
        }

        public void Consume(EventBatch events, LogicSnapshot snapshot)
        {
            foreach (var fact in events.EventsInSequenceOrder)
            {
                if (fact is UnitCreatedEvent created) CreateView(created, snapshot);
                foreach (var unit in snapshot.Units)
                    if (_byUnit.TryGetValue(unit.UnitId, out var view) && view != null) view.Consume(fact);
                Feedback.Consume(fact);
            }
            foreach (var unit in snapshot.Units)
                if (_byUnit.TryGetValue(unit.UnitId, out var view) && view != null)
                { view.ApplyMovementSnapshot(snapshot); view.ApplySnapshot(unit); }
        }

        private void CreateView(UnitCreatedEvent created, LogicSnapshot snapshot)
        {
            if (_byUnit.ContainsKey(created.UnitId.Value))
                throw new LogicDefinitionException("VIEW_CREATED_UNIT_DUPLICATE", created.SpawnId);
            UnitSnapshot unit = null; CombatUnitView template = null;
            foreach (var candidate in snapshot.Units)
                if (candidate.UnitId == created.UnitId.Value) unit = candidate;
            if (unit == null || unit.DefinitionId != created.DefinitionId.Value || unit.FactionId != created.FactionId.Value)
                throw new LogicDefinitionException("VIEW_CREATED_FACT_MISMATCH", created.SpawnId);
            if (TryGetVisualPrefab(unit, out var prefab))
            {
                var createdView = CreatePrefabView(unit, prefab);
                createdView.BindCreated(unit);
                _byUnit.Add(unit.UnitId, createdView);
                return;
            }
            foreach (var candidate in _byUnit.Values)
                if (candidate != null && candidate.LatestSnapshot.DefinitionId == unit.DefinitionId
                    && (template == null || candidate.UnitId.Value < template.UnitId.Value)) template = candidate;
            if (template == null)
            {
                if (!unit.Traits.IsCombatant) return;
                throw new LogicDefinitionException("VIEW_CREATED_TEMPLATE_MISSING", unit.DefinitionId);
            }
            var view = Instantiate(template.gameObject, transform).GetComponent<CombatUnitView>();
            view.gameObject.name = "UnitView-" + unit.UnitId;
            view.BindCreated(unit); _createdViews.Add(view); _byUnit.Add(unit.UnitId, view);
        }

        private bool TryGetVisualPrefab(UnitSnapshot unit, out GameObject prefab)
        {
            prefab = null;
            return _grid != null && _seed != null
                && _seed.UnitVisuals.TryGetValue(new UnitDefinitionId(unit.DefinitionId), out prefab) && prefab != null;
        }

        private CombatUnitView CreatePrefabView(UnitSnapshot unit, GameObject prefab)
        {
            var root = new GameObject("UnitView-" + unit.UnitId);
            root.transform.SetParent(_grid.transform, false);
            var view = root.AddComponent<CombatUnitView>();
            _createdViews.Add(view);
            view.Configure(string.Empty, _grid);
            var body = Instantiate(prefab, root.transform, false);
            view.ConfigureBody(body.transform, body.GetComponentInChildren<Animator>());
            if (body.TryGetComponent<FootprintModelView>(out var model))
            {
                var definition = _seed.Definition.FindUnit(new UnitDefinitionId(unit.DefinitionId));
                view.ConfigureFootprintModel(model, _seed.Definition.FindVolume(definition.VolumeSpecId));
            }
            return view;
        }
    }
}
