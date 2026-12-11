using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains functions for adding entities to a the collections of entities that are getting sent to
// a player this tick..
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Iterate over chunks that are visible to a player and add entities to the game-state.
    /// </summary>
    private void AddPvsChunks(PvsSession pvsSession)
    {
        foreach (var (chunk, distance, lod) in CollectionsMarshal.AsSpan(pvsSession.Chunks)) // ADT-Tweak
        {
            AddPvsChunk(chunk, distance, lod, pvsSession); // ADT-Tweak
        }
    }

    /// <summary>
    /// Add all entities on a given PVS chunk to a clients game-state.
    /// </summary>
    private void AddPvsChunk(PvsChunk chunk, float distance, PvsLodViewer lod, PvsSession session) // ADT-Tweak
    {
        // Each root nodes should simply be a map or a grid entity.
        DebugTools.Assert(Exists(chunk.Root), $"Chunk root does not exist!");
        DebugTools.Assert(Exists(chunk.Map), $"Map does not exist!.");
        DebugTools.Assert(HasComp<MapComponent>(chunk.Root) || HasComp<MapGridComponent>(chunk.Root));

        var fromTick = session.FromTick;
        var mask = session.VisMask;

        // Send the map.
        if (!AddEntity(session, chunk.Map, fromTick))
            return;

        // Send the grid
        if (chunk.Map.Owner != chunk.Root.Owner && !AddEntity(session, chunk.Root, fromTick))
            return;

        // Get the number of entities to send (i.e., basic LOD restrictions)
        // We add chunk-size here so that its consistent with the normal PVS range setting.
        // I.e., distance here is the Chebyshev distance to the centre of each chunk, but the normal pvs range only
        // required that the chunk be touching the box, not the centre.
        var count = distance <=  (_viewSize + ChunkSize) / 2
            ? chunk.Contents.Count
            : chunk.LodCounts[0];

        // Send entities on the chunk.
        var span = CollectionsMarshal.AsSpan(chunk.Contents)[..count];
        foreach (ref var ent in span)
        {
            ref var meta = ref _metadataMemory.GetRef(ent.Ptr.Index);
            meta.Validate(ent.Meta);
            if ((mask & meta.VisMask) == meta.VisMask)
                AddEntity(session, ref ent, ref meta, fromTick, lod, chunk.Root.Owner); // ADT-Tweak
        }
    }

    // ADT-Tweak-Start
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static GameTick LodBase(ref PvsData data, GameTick tick)
    {
        return data.LodPendingBase != GameTick.Zero && data.LodPendingBase < tick ? data.LodPendingBase : tick;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkLodSent(ref PvsData data)
    {
        if (data.LodPendingBase != GameTick.Zero)
            data.LodPendingSentAt = _gameTiming.CurTick;
    }

    private bool DeferByLod(EntityUid uid, in PvsLodViewer lod, EntityUid root)
    {
        if (!_lodEnabled || _lodInterval <= 1 || !lod.Enabled)
            return false;

        if (_lodGridQuery.HasComponent(uid) || _lodMapQuery.HasComponent(uid))
            return false;

        if (!TryGetLodRoot(uid, root, out var top))
            return false;

        if ((_gameTiming.CurTick.Value + (uint) top.Id) % _lodInterval == 0)
            return false;

        if (_lodPhysicsQuery.TryGetComponent(top, out var body) && body.LinearVelocity.LengthSquared() > _lodMaxSpeedSquared)
            return false;

        return EntityScreenOverflow(top, root, lod) > _lodMargin;
    }

    private bool TryGetLodRoot(EntityUid uid, EntityUid root, out EntityUid top)
    {
        top = uid;
        if (!_xformQuery.TryGetComponent(uid, out var xform))
            return false;

        for (var depth = 0; xform.ParentUid != root; depth++)
        {
            top = xform.ParentUid;
            if (depth > 16 || !_xformQuery.TryGetComponent(top, out xform))
                return false;
        }

        return true;
    }

    private void FlushDeferredAncestors(PvsSession session, EntityUid uid, EntityUid root)
    {
        if (!_lodEnabled || root == default || !_xformQuery.TryGetComponent(uid, out var xform))
            return;

        var parent = xform.ParentUid;
        for (var depth = 0; parent.IsValid() && parent != root && depth <= 16; depth++)
        {
            if (!_metaQuery.TryGetComponent(parent, out var meta) || meta.PvsData == PvsIndex.Invalid)
                return;

            ref var data = ref session.DataMemory.GetRef(meta.PvsData.Index);
            if (data.LastSeen == _gameTiming.CurTick
                && data.LodPendingBase != GameTick.Zero
                && data.LodPendingSentAt != _gameTiming.CurTick)
            {
                var state = GetEntityState(session.Session, parent, LodBase(ref data, session.FromTick), meta);
                MarkLodSent(ref data);
                if (!state.Empty)
                    session.States.Add(state);
                else
                    ReturnEntityState(state);
            }

            if (!_xformQuery.TryGetComponent(parent, out xform))
                return;

            parent = xform.ParentUid;
        }
    }
    // ADT-Tweak-End

    /// <summary>
    /// Attempt to add an entity to the to-send lists, while respecting pvs budgets.
    /// </summary>
    /// <returns>Returns false if the entity would exceed the client's PVS budget.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddEntity(PvsSession session, ref PvsChunk.ChunkEntity ent, ref PvsMetadata meta,
        GameTick fromTick, PvsLodViewer lod = default, EntityUid root = default) // ADT-Tweak
    {
        DebugTools.Assert(fromTick < _gameTiming.CurTick);
        ref var data = ref session.DataMemory.GetRef(ent.Ptr.Index);

        if (data.LastSeen == _gameTiming.CurTick)
            return;

        if (meta.LifeStage >= EntityLifeStage.Terminating)
        {
            Log.Error($"Attempted to send deleted entity: {ToPrettyString(ent.Uid)}, Meta lifestage: {ent.Meta.EntityLifeStage}, PVS lifestage: {meta.LifeStage}.\n{Environment.StackTrace}");
            return;
        }

        var (entered,budgetExceeded) = IsEnteringPvsRange(ref data, fromTick, ref session.Budget);

        if (budgetExceeded)
            return;

        data.LastSeen = _gameTiming.CurTick;
        session.ToSend!.Add(ent.Ptr);

        if (session.RequestedFull)
        {
            var state = GetFullEntityState(session.Session, ent.Uid, ent.Meta);
            session.States.Add(state);
            return;
        }

        if (entered)
        {
            var state = GetEntityState(session.Session, ent.Uid, LodBase(ref data, data.EntityLastAcked), ent.Meta); // ADT-Tweak
            MarkLodSent(ref data); // ADT-Tweak
            session.States.Add(state);
            FlushDeferredAncestors(session, ent.Uid, root); // ADT-Tweak
            return;
        }

        // ADT-Tweak-Start
        var baseTick = LodBase(ref data, fromTick);
        if (meta.LastModifiedTick <= baseTick)
            return;

        if (DeferByLod(ent.Uid, lod, root))
        {
            if (data.LodPendingBase == GameTick.Zero)
                data.LodPendingBase = fromTick;
            return;
        }

        var entState = GetEntityState(session.Session, ent.Uid, baseTick, ent.Meta);
        MarkLodSent(ref data);
        FlushDeferredAncestors(session, ent.Uid, root);
        // ADT-Tweak-End

        if (!entState.Empty)
            session.States.Add(entState);
        else
            ReturnEntityState(entState);
    }

    /// <summary>
    /// Attempt to add an entity to the to-send lists, while respecting pvs budgets.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AddEntity(PvsSession session, Entity<MetaDataComponent> entity, GameTick fromTick)
    {
        DebugTools.Assert(fromTick < _gameTiming.CurTick);
        ref var data = ref session.DataMemory.GetRef(entity.Comp.PvsData.Index);

        if (data.LastSeen == _gameTiming.CurTick)
            return true;

        var (entered,budgetExceeded) = IsEnteringPvsRange(ref data, fromTick, ref session.Budget);

        if (budgetExceeded)
            return false;

        var (uid, meta) = entity;

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (meta == null)
        {
            Log.Error($"Encountered null metadata in EntityData. Entity: {ToPrettyString(uid)}");
            return false;
        }

        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            // This can happen if some entity was some removed from it's parent while that parent was being deleted.
            // As a result the entity was marked for deletion but was never actually properly deleted.

            bool queued;
            lock (_toDelete)
            {
                queued = EntityManager.IsQueuedForDeletion(uid) || _toDelete.Contains(uid);
                if (!queued)
                    _toDelete.Add(uid);
            }

            var rep = new EntityStringRepresentation(entity);
            Log.Error($"Attempted to add a deleted entity to PVS send set: '{rep}'. Deletion queued: {queued}. Trace:\n{Environment.StackTrace}");
            return false;
        }

        data.LastSeen = _gameTiming.CurTick;
        session.ToSend!.Add(entity.Comp.PvsData);

        // TODO PVS PERFORMANCE
        // Investigate whether its better to defer actually creating the entity state & populating session.States here?
        // I.e., should be be constructing the to-send list & to-get-states lists, and then separately getting all states
        // after we have gotten all entities? If the CPU can focus on only processing data in session.DataMemory without
        // having to access miscellaneous component info, maybe it will be faster?
        // Though for that to work I guess it also has to avoid accessing the metadata component's lifestage?

        if (session.RequestedFull)
        {
            var state = GetFullEntityState(session.Session, uid, meta);
            session.States.Add(state);
            return true;
        }

        if (entered)
        {
            var state = GetEntityState(session.Session, uid, LodBase(ref data, data.EntityLastAcked), meta); // ADT-Tweak
            MarkLodSent(ref data); // ADT-Tweak
            session.States.Add(state);
            return true;
        }

        // ADT-Tweak-Start
        var baseTick = LodBase(ref data, fromTick);
        if (meta.EntityLastModifiedTick <= baseTick)
            return true;

        var entState = GetEntityState(session.Session, uid, baseTick, meta);
        MarkLodSent(ref data);
        // ADT-Tweak-End

        if (!entState.Empty)
            session.States.Add(entState);
        else
            ReturnEntityState(entState);

        return true;
    }

    /// <summary>
    /// This method figures out whether a given entity is currently entering a player's PVS range.
    /// This method will also check that the player's PVS entry budget is not being exceeded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (bool Entering, bool BudgetExceeded) IsEnteringPvsRange(
        ref PvsData data,
        GameTick fromTick,
        ref PvsBudget budget)
    {
        var enteredSinceLastSent = fromTick == GameTick.Zero
                                   || data.LastSeen == GameTick.Zero
                                   || data.LastSeen != _gameTiming.CurTick - 1;

        var entering = enteredSinceLastSent
                      || data.EntityLastAcked == GameTick.Zero
                      || data.EntityLastAcked < fromTick // this entity was not in the last acked state.
                      || data.LastLeftView >= fromTick; // entity left and re-entered sometime after the last acked tick

        // If the entity is entering, but we already sent this entering entity in the last message, we won't add it to
        // the budget. Chances are the packet will arrive in a nice and orderly fashion, and the client will stick to
        // their requested budget. However this can cause issues if a packet gets dropped, because a player may create
        // 2x or more times the normal entity creation budget.
        if (enteredSinceLastSent)
        {
            if (budget.NewCount >= budget.NewLimit || budget.EnterCount >= budget.EnterLimit)
                return (entering, true);

            budget.EnterCount++;

            if (data.EntityLastAcked == GameTick.Zero)
                budget.NewCount++;
        }

        return (entering, false);
    }
}
