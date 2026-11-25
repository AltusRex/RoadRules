using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace RoadRules
{
    /// <summary>
    /// One non-default physical lane rule, stored on the edge entity so it is written into the
    /// save with the road. The in-memory registry in <see cref="RoadRulesSystem"/> is rebuilt
    /// from these buffers after a save loads and after the game regenerates an edge's lanes.
    /// </summary>
    [InternalBufferCapacity(0)]
    public struct SavedLaneRule : IBufferElementData, ISerializable
    {
        private const int kDataVersion = 1;

        public bool IsInvert;
        public ushort CarriagewayGroup;
        public int PhysicalIndex;
        /// <summary>Physical lane count of the carriageway when the rule was saved.</summary>
        public int PhysicalCount;
        public float LateralOffset;
        public int AllowedVehicles;
        public bool LocalAccessOnly;
        public bool IsClosed;
        public float CustomSpeedLimitKph;
        public int Preset;

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(kDataVersion);
            writer.Write(IsInvert);
            writer.Write(CarriagewayGroup);
            writer.Write(PhysicalIndex);
            writer.Write(PhysicalCount);
            writer.Write(LateralOffset);
            writer.Write(AllowedVehicles);
            writer.Write(LocalAccessOnly);
            writer.Write(IsClosed);
            writer.Write(CustomSpeedLimitKph);
            writer.Write(Preset);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out int version);
            reader.Read(out IsInvert);
            reader.Read(out CarriagewayGroup);
            reader.Read(out PhysicalIndex);
            reader.Read(out PhysicalCount);
            reader.Read(out LateralOffset);
            reader.Read(out AllowedVehicles);
            reader.Read(out LocalAccessOnly);
            reader.Read(out IsClosed);
            reader.Read(out CustomSpeedLimitKph);
            reader.Read(out Preset);
        }

        public static bool IsNonDefault(PhysicalRoadLane lane)
        {
            return lane.Preset != LaneRulePreset.DefaultAll || lane.IsClosed || lane.LocalAccessOnly ||
                   lane.AllowedVehicles != VehicleAccessFlags.All || lane.CustomSpeedLimitKph > 0f;
        }
    }

    public partial class RoadRulesSystem
    {
        /// <summary>
        /// Lanes further apart than this (metres) are never treated as the same lane when the
        /// lane count changes. Roughly half a CS2 car lane, so a neighbour is never mistaken for it.
        /// </summary>
        private const float kRemapToleranceMeters = 1.5f;

        private EntityQuery m_SavedRulesQuery;
        private EntityQuery m_UpdatedSavedRulesQuery;
        private bool m_RestorePending;

        private void CreatePersistenceQueries()
        {
            m_SavedRulesQuery = GetEntityQuery(
                ComponentType.ReadOnly<SavedLaneRule>(),
                ComponentType.ReadOnly<Edge>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_UpdatedSavedRulesQuery = GetEntityQuery(
                ComponentType.ReadOnly<SavedLaneRule>(),
                ComponentType.ReadOnly<Edge>(),
                ComponentType.ReadOnly<Updated>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            // Lanes and the path graph are rebuilt during the first simulation frames, so restore
            // on the next OnUpdate rather than here.
            m_RestorePending = true;
        }

        /// <summary>Called from OnUpdate. Restores saved rules after load and after lane rebuilds.</summary>
        private void UpdatePersistence()
        {
            if (m_RestorePending)
            {
                m_RestorePending = false;
                RestoreFromQuery(m_SavedRulesQuery, onlyIfStale: false);
                return;
            }

            if (!m_UpdatedSavedRulesQuery.IsEmptyIgnoreFilter)
                RestoreFromQuery(m_UpdatedSavedRulesQuery, onlyIfStale: true);
        }

        private void RestoreFromQuery(EntityQuery query, bool onlyIfStale)
        {
            NativeArray<Entity> edges = query.ToEntityArray(Allocator.Temp);
            int restoredLanes = 0;
            try
            {
            for (int e = 0; e < edges.Length; e++)
            {
                Entity edge = edges[e];
                DynamicBuffer<SavedLaneRule> buffer = EntityManager.GetBuffer<SavedLaneRule>(edge, true);
                if (buffer.Length == 0)
                    continue;

                // Group the saved rules by carriageway.
                var byCarriageway = new Dictionary<EdgeCarriagewayKey, List<SavedLaneRule>>();
                for (int i = 0; i < buffer.Length; i++)
                {
                    SavedLaneRule saved = buffer[i];
                    var key = new EdgeCarriagewayKey { EdgeEntity = edge, IsInvert = saved.IsInvert, CarriagewayGroup = saved.CarriagewayGroup };
                    if (!byCarriageway.TryGetValue(key, out var list))
                        byCarriageway[key] = list = new List<SavedLaneRule>();
                    list.Add(saved);
                }

                foreach (var pair in byCarriageway)
                {
                    if (onlyIfStale && m_RuleRegistry.TryGetValue(pair.Key, out var existing) && !IsRecordStale(existing))
                        continue;

                    string dirName = pair.Key.IsInvert ? "Opposing / Inverted Carriageway" : "Forward Carriageway";
                    EdgeRulesRecord record = BuildDefaultRecordForCarriageway(edge, pair.Key.IsInvert, pair.Key.CarriagewayGroup, dirName);
                    if (record.PhysicalLanes.Count == 0)
                        continue;

                    int mapped = ApplySavedRules(pair.Value, record);
                    m_RuleRegistry[pair.Key] = record;
                    if (CurrentRecord != null && SelectedEdge == edge &&
                        SelectedIsInvert == pair.Key.IsInvert && SelectedCarriagewayGroup == pair.Key.CarriagewayGroup)
                        CurrentRecord = record;

                    for (int i = 0; i < record.PhysicalLanes.Count; i++)
                    {
                        if (SavedLaneRule.IsNonDefault(record.PhysicalLanes[i]))
                            RoadRulesPathfindSystem.Instance?.EnforcePhysicalLane(record.PhysicalLanes[i], invalidateExistingVehicles: onlyIfStale);
                    }
                    restoredLanes += mapped;

                    if (mapped < pair.Value.Count)
                        Log.Warn($"[RoadRules] Edge #{edge.Index} group={pair.Key.CarriagewayGroup}: restored {mapped} of {pair.Value.Count} saved lane rules; the rest had no matching lane after the road changed.");

                    // Re-save so stored indices and offsets match the current lanes.
                    PersistRecord(record);
                }
            }

            }
            finally
            {
                edges.Dispose();
            }

            if (restoredLanes > 0)
                Log.Info($"[RoadRules] Restored {restoredLanes} saved lane rules ({(onlyIfStale ? "after lane rebuild" : "after load")}).");
        }

        /// <summary>A record is stale when the game has replaced any of the lane entities it routes through.</summary>
        private bool IsRecordStale(EdgeRulesRecord record)
        {
            if (record?.PhysicalLanes == null || record.PhysicalLanes.Count == 0)
                return true;
            for (int i = 0; i < record.PhysicalLanes.Count; i++)
            {
                var routing = record.PhysicalLanes[i].RoutingEntities;
                for (int r = 0; r < routing.Count; r++)
                {
                    Entity ent = routing[r];
                    if (ent == Entity.Null || !EntityManager.Exists(ent) || EntityManager.HasComponent<Deleted>(ent))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Copies saved rules onto freshly built lanes. Same lane count: by index. Different count:
        /// each saved rule goes to the lane at the nearest lateral offset, if one is within
        /// <see cref="kRemapToleranceMeters"/> and not already taken. Returns the number applied.
        /// </summary>
        private static int ApplySavedRules(List<SavedLaneRule> saved, EdgeRulesRecord record)
        {
            int count = record.PhysicalLanes.Count;
            bool sameTopology = saved.Count > 0 && saved[0].PhysicalCount == count;
            var taken = new bool[count];
            int applied = 0;

            for (int s = 0; s < saved.Count; s++)
            {
                SavedLaneRule rule = saved[s];
                int target = -1;

                if (sameTopology)
                {
                    if (rule.PhysicalIndex >= 0 && rule.PhysicalIndex < count)
                        target = rule.PhysicalIndex;
                }
                else
                {
                    target = FindNearestLane(record.PhysicalLanes, rule.LateralOffset, taken);
                }

                if (target < 0 || taken[target])
                    continue;

                taken[target] = true;
                PhysicalRoadLane lane = record.PhysicalLanes[target];
                lane.AllowedVehicles = (VehicleAccessFlags)rule.AllowedVehicles & VehicleAccessFlags.All;
                lane.LocalAccessOnly = rule.LocalAccessOnly;
                lane.IsClosed = rule.IsClosed;
                lane.CustomSpeedLimitKph = rule.CustomSpeedLimitKph;
                lane.Preset = Enum.IsDefined(typeof(LaneRulePreset), rule.Preset) ? (LaneRulePreset)rule.Preset : LaneRulePreset.Custom;
                applied++;
            }

            return applied;
        }

        private static int FindNearestLane(List<PhysicalRoadLane> lanes, float lateralOffset, bool[] taken)
        {
            int best = -1;
            float bestDistance = kRemapToleranceMeters;
            for (int i = 0; i < lanes.Count; i++)
            {
                if (taken[i])
                    continue;
                float distance = math.abs(lanes[i].LateralOffset - lateralOffset);
                if (distance <= bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
            return best;
        }

        /// <summary>
        /// Remaps rules from a previous in-memory record when the lane count changed, instead of
        /// discarding them. Used by <see cref="InspectEntity"/>.
        /// </summary>
        private static int RemapRulesByOffset(EdgeRulesRecord previous, EdgeRulesRecord record)
        {
            var saved = new List<SavedLaneRule>();
            for (int i = 0; i < previous.PhysicalLanes.Count; i++)
            {
                PhysicalRoadLane lane = previous.PhysicalLanes[i];
                if (!SavedLaneRule.IsNonDefault(lane))
                    continue;
                saved.Add(ToSaved(lane, i, previous.PhysicalLanes.Count, previous.IsInvert, previous.CarriagewayGroup));
            }
            return ApplySavedRules(saved, record);
        }

        private static SavedLaneRule ToSaved(PhysicalRoadLane lane, int index, int count, bool isInvert, ushort group)
        {
            return new SavedLaneRule
            {
                IsInvert = isInvert,
                CarriagewayGroup = group,
                PhysicalIndex = index,
                PhysicalCount = count,
                LateralOffset = lane.LateralOffset,
                AllowedVehicles = (int)lane.AllowedVehicles,
                LocalAccessOnly = lane.LocalAccessOnly,
                IsClosed = lane.IsClosed,
                CustomSpeedLimitKph = lane.CustomSpeedLimitKph,
                Preset = (int)lane.Preset
            };
        }

        /// <summary>
        /// Writes the record's non-default lanes onto its edge so they are saved with the game.
        /// Rules for other carriageways on the same edge are kept. An edge with no rules left has
        /// its buffer removed, so untouched roads carry no extra data.
        /// </summary>
        private void PersistRecord(EdgeRulesRecord record)
        {
            if (record == null)
                return;
            Entity edge = record.EdgeEntity;
            if (edge == Entity.Null || !EntityManager.Exists(edge) || EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge))
                return;

            try
            {
                var kept = new List<SavedLaneRule>();
                if (EntityManager.HasBuffer<SavedLaneRule>(edge))
                {
                    DynamicBuffer<SavedLaneRule> current = EntityManager.GetBuffer<SavedLaneRule>(edge, true);
                    for (int i = 0; i < current.Length; i++)
                    {
                        if (current[i].IsInvert != record.IsInvert || current[i].CarriagewayGroup != record.CarriagewayGroup)
                            kept.Add(current[i]);
                    }
                }

                int count = record.PhysicalLanes.Count;
                for (int i = 0; i < count; i++)
                {
                    if (SavedLaneRule.IsNonDefault(record.PhysicalLanes[i]))
                        kept.Add(ToSaved(record.PhysicalLanes[i], i, count, record.IsInvert, record.CarriagewayGroup));
                }

                if (kept.Count == 0)
                {
                    if (EntityManager.HasBuffer<SavedLaneRule>(edge))
                        EntityManager.RemoveComponent<SavedLaneRule>(edge);
                    return;
                }

                DynamicBuffer<SavedLaneRule> buffer = EntityManager.HasBuffer<SavedLaneRule>(edge)
                    ? EntityManager.GetBuffer<SavedLaneRule>(edge)
                    : EntityManager.AddBuffer<SavedLaneRule>(edge);
                buffer.Clear();
                for (int i = 0; i < kept.Count; i++)
                    buffer.Add(kept[i]);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"RoadRulesSystem.PersistRecord: failed to save rules on edge #{edge.Index}.");
            }
        }
    }
}
