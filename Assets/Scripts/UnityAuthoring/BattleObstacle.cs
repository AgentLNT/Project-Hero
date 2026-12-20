using System;
using ProjectHero.Authoring;
using ProjectHero.Logic.Grid;
using ProjectHero.UnityView;
using UnityEngine;

namespace ProjectHero.Core.Compatibility.Authoring
{
    [DisallowMultipleComponent, RequireComponent(typeof(CombatUnitView))]
    public sealed class BattleObstacle : MonoBehaviour
    {
        public BattleUnitProfile Profile;
        public string SlotId;
        public GridDirection Facing;

        internal BattleUnitSceneSlot Read(GridView grid)
        {
            var cell = grid.WorldToGrid(transform.position);
            return new BattleUnitSceneSlot
            {
                SlotId = string.IsNullOrWhiteSpace(SlotId)
                    ? FormattableString.Invariant($"obstacle.{cell.X}.{cell.Y}").Replace("-", "n")
                    : SlotId,
                Profile = Profile,
                Position = new Vector2Int(cell.X, cell.Y),
                Facing = Facing,
                SceneView = GetComponent<CombatUnitView>()
            };
        }
    }
}
