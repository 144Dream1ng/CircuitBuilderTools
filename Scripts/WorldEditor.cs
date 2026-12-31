using System.Collections.Generic;
using PugMod;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace CircuitBuilderTools
{
    public struct PlacedTile
    {
        public int2 Pos;
        public TileCD Tile;
    }

    public class PlacedObject
    {
        public ObjectDataCD Data;
        public float3 Position;
        public quaternion Rotation;
        public bool HasDirection;
        public DirectionCD Direction;
        public bool HasColor;
        public PaintableObjectCD Color;
        /// Variation that means "facing up" for objects that store their facing there, otherwise -1.
        public int FirstFacing = -1;

        bool FacesByVariation
        {
            get { return FirstFacing >= 0 && Data.variation >= FirstFacing && Data.variation < FirstFacing + 4; }
        }

        /// Zero when the object has no facing.
        public int2 Facing
        {
            get
            {
                if (HasDirection) return new int2(Mathf.RoundToInt(Direction.direction.x), Mathf.RoundToInt(Direction.direction.z));
                if (FacesByVariation) return DirectionBasedOnVariationCD.GetDirectionFromVariation(Data.variation - FirstFacing, false);
                return int2.zero;
            }
        }

        /// Changes the facing only; the position is up to the caller. Mirrors left-right first, then turns clockwise.
        public PlacedObject Transformed(bool mirror, int turns)
        {
            PlacedObject copy = (PlacedObject)MemberwiseClone();
            if (FacesByVariation)
            {
                int facing = Data.variation - FirstFacing;
                if (mirror) facing = (4 - facing) % 4;
                copy.Data.variation = FirstFacing + (facing + turns) % 4;
            }
            if (HasDirection)
            {
                float3 d = Direction.direction;
                if (mirror) d.x = -d.x;
                for (int i = 0; i < turns; i++) d = new float3(d.z, d.y, -d.x);
                copy.Direction.direction = d;
            }
            return copy;
        }

        public PlacedObject MovedBy(int2 offset)
        {
            PlacedObject copy = (PlacedObject)MemberwiseClone();
            copy.Position += new float3(offset.x, 0f, offset.y);
            return copy;
        }

        // Variation is left out on purpose: levers, doors and gates change it while running.
        public string Key
        {
            get
            {
                return (int)Data.objectID + ":" + Mathf.RoundToInt(Position.x * 4f) + ":" + Mathf.RoundToInt(Position.z * 4f);
            }
        }
    }

    public class AreaContent
    {
        public List<PlacedTile> Tiles = new List<PlacedTile>();
        public List<PlacedObject> Objects = new List<PlacedObject>();

        public static int2 TransformCell(int2 cell, bool mirror, int turns)
        {
            if (mirror) cell.x = -cell.x;
            for (int i = 0; i < turns; i++) cell = new int2(cell.y, -cell.x);
            return cell;
        }
    }

    public class Edit
    {
        public List<PlacedTile> AddedTiles = new List<PlacedTile>();
        public List<PlacedTile> RemovedTiles = new List<PlacedTile>();
        public List<PlacedObject> AddedObjects = new List<PlacedObject>();
        public List<PlacedObject> RemovedObjects = new List<PlacedObject>();

        public int Count
        {
            get { return AddedTiles.Count + RemovedTiles.Count + AddedObjects.Count + RemovedObjects.Count; }
        }
    }

    /// Reads and changes the server world. Only works when this game hosts the world.
    public class WorldEditor
    {
        World world;
        EntityQuery objectQuery;
        EntityQuery tileUpdateQuery;
        EntityQuery databaseQuery;
        EntityQuery syncQuery;
        // Set on objects whose variation 0 is a free-standing form and 1-4 are the four facings.
        const int FacingStartsAtOneProperty = -377237680;
        const int GoesOnWallSideProperty = 121328368;
        const int HasFormsProperty = -11102812;
        readonly HashSet<Entity> widened = new HashSet<Entity>();

        public bool Ready
        {
            get
            {
                World current = API.Server.World;
                if (current == null || !current.IsCreated)
                {
                    world = null;
                    return false;
                }
                if (current != world) Attach(current);
                return !tileUpdateQuery.IsEmptyIgnoreFilter && !databaseQuery.IsEmptyIgnoreFilter;
            }
        }

        void Attach(World current)
        {
            world = current;
            widened.Clear();
            objectQuery = API.Server.GetEntityQuery(new[]
            {
                ComponentType.ReadOnly<ObjectDataCD>(),
                ComponentType.ReadOnly<ObjectTypeCD>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.Exclude<TileCD>(),
                ComponentType.Exclude<EntityDestroyedCD>(),
                ComponentType.Exclude<PickUpItemCD>(),
                ComponentType.Exclude<ProjectileCD>(),
                ComponentType.Exclude<PlayerGhost>()
            });
            tileUpdateQuery = API.Server.GetEntityQuery(new[] { ComponentType.ReadWrite<TileUpdateBuffer>() });
            databaseQuery = API.Server.GetEntityQuery(new[] { ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>() });
            syncQuery = API.Server.GetEntityQuery(new[]
            {
                ComponentType.ReadOnly<ObjectTypeCD>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GhostInstance>(),
                ComponentType.Exclude<OverrideClientSyncDistanceCD>(),
                ComponentType.Exclude<PlayerGhost>()
            });
        }

        TileAccessor Tiles()
        {
            world.EntityManager.CompleteAllTrackedJobs();
            return new TileAccessor(world.GetExistingSystemManaged<PugQuerySystem>());
        }

        // ---------- reading ----------

        /// builtOnly keeps wiring, floors and the like, and leaves the natural terrain out.
        public AreaContent Read(int2 min, int2 max, bool builtOnly)
        {
            AreaContent area = new AreaContent();
            TileAccessor accessor = Tiles();
            for (int x = min.x; x <= max.x; x++)
            {
                for (int y = min.y; y <= max.y; y++)
                {
                    int2 pos = new int2(x, y);
                    NativeArray<TileCD> tiles = accessor.Get(pos, Allocator.Temp);
                    for (int i = 0; i < tiles.Length; i++)
                    {
                        TileCD tile = tiles[i];
                        if (tile.tileType == TileType.none) continue;
                        if (builtOnly ? !IsBuilt(tile.tileType) : IsNoise(tile.tileType)) continue;
                        area.Tiles.Add(new PlacedTile { Pos = pos, Tile = tile });
                    }
                    tiles.Dispose();
                }
            }

            NativeArray<Entity> entities = objectQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                PlacedObject found;
                if (TryRead(entities[i], min, max, out found)) area.Objects.Add(found);
            }
            entities.Dispose();
            return area;
        }

        bool TryRead(Entity entity, int2 min, int2 max, out PlacedObject found)
        {
            found = null;
            EntityManager em = world.EntityManager;
            if (em.GetComponentData<ObjectTypeCD>(entity).Value != ObjectType.PlaceablePrefab) return false;
            LocalTransform transform = em.GetComponentData<LocalTransform>(entity);
            float3 p = transform.Position;
            if (p.x < min.x - 0.5f || p.x >= max.x + 0.5f || p.z < min.y - 0.5f || p.z >= max.y + 0.5f) return false;

            found = new PlacedObject
            {
                Data = em.GetComponentData<ObjectDataCD>(entity),
                Position = p,
                Rotation = transform.Rotation
            };
            if (em.HasComponent<DirectionCD>(entity))
            {
                found.HasDirection = true;
                found.Direction = em.GetComponentData<DirectionCD>(entity);
            }
            if (em.HasComponent<DirectionBasedOnVariationCD>(entity))
            {
                bool startsAtOne = em.HasComponent<Pug.Properties.ObjectPropertiesCD>(entity)
                    && em.GetComponentData<Pug.Properties.ObjectPropertiesCD>(entity).Has(FacingStartsAtOneProperty);
                found.FirstFacing = startsAtOne ? 1 : 0;
            }
            if (em.HasComponent<PaintableObjectCD>(entity))
            {
                found.HasColor = true;
                found.Color = em.GetComponentData<PaintableObjectCD>(entity);
            }
            return true;
        }

        public static bool IsBuilt(TileType type)
        {
            switch (type)
            {
                case TileType.circuitPlate:
                case TileType.floor:
                case TileType.bridge:
                case TileType.fence:
                case TileType.rug:
                case TileType.rail:
                case TileType.litFloor:
                case TileType.looseFlooring:
                    return true;
                default:
                    return false;
            }
        }

        static bool IsNoise(TileType type)
        {
            return type == TileType.debris || type == TileType.debris2 || type == TileType.smallGrass
                || type == TileType.smallStones || type == TileType.groundSlime || type == TileType.wateredGround;
        }

        // ---------- editing ----------

        /// The held item as a one-item area that covers the cell (0, 0), or null when it cannot be placed this way.
        /// Follows PlaceObjectSlot.PlaceItem: facing and form are the ones the player picked with the rotate key.
        public AreaContent FromHeldItem(ObjectDataCD held, PlacementCD placement)
        {
            if (held.objectID == ObjectID.None) return null;
            EntityManager em = world.EntityManager;
            var bank = databaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            ref PugDatabase.EntityObjectInfo info = ref PugDatabase.GetEntityObjectInfo(held.objectID, bank, held.variation);
            if (info.objectID == ObjectID.None || info.objectType != ObjectType.PlaceablePrefab || info.prefabEntities.Length == 0) return null;
            Entity prefab = info.prefabEntities[0];
            if (!em.Exists(prefab)) return null;

            AreaContent content = new AreaContent();
            if (em.HasComponent<TileCD>(prefab))
            {
                if (!IsBuilt(info.tileType) && info.tileType != TileType.wall) return null;
                TileCD tile = new TileCD { tileset = info.tileset, tileType = info.tileType };
                content.Tiles.Add(new PlacedTile { Pos = int2.zero, Tile = tile });
                return content;
            }
            if (info.tileType != TileType.none) return null;

            PlacedObject obj = new PlacedObject { Data = held, Rotation = quaternion.identity };
            obj.Data.amount = 1;
            bool hasProperties = em.HasComponent<Pug.Properties.ObjectPropertiesCD>(prefab);
            Pug.Properties.ObjectPropertiesCD properties = hasProperties
                ? em.GetComponentData<Pug.Properties.ObjectPropertiesCD>(prefab) : default(Pug.Properties.ObjectPropertiesCD);
            if (em.HasComponent<DirectionBasedOnVariationCD>(prefab))
            {
                obj.FirstFacing = hasProperties && properties.Has(FacingStartsAtOneProperty) ? 1 : 0;
                if (!hasProperties || !properties.Has(GoesOnWallSideProperty)) obj.Data.variation = placement.rotationVariationToPlace;
            }
            else if (hasProperties && properties.Has(HasFormsProperty)) obj.Data.variation = placement.nonRotationVariationToPlace;
            if (em.HasComponent<DirectionCD>(prefab))
            {
                int2 facing = DirectionBasedOnVariationCD.GetDirectionFromVariation(placement.rotationVariationToPlace, false);
                obj.HasDirection = true;
                obj.Direction = em.GetComponentData<DirectionCD>(prefab);
                obj.Direction.direction = new float3(facing.x, 0f, facing.y);
            }
            int2 center = DoubledCenter(obj);
            content.Objects.Add(obj.MovedBy(new int2(-center.x >> 1, -center.y >> 1)));
            return content;
        }

        /// Places the item on every given cell where it fits, without overlaps and never on the player.
        public Edit PlaceAlong(AreaContent item, List<int2> cells, int2 player)
        {
            AreaContent line = new AreaContent();
            foreach (int2 cell in cells)
            {
                foreach (PlacedTile tile in item.Tiles)
                    if (tile.Tile.tileType != TileType.wall || !cell.Equals(player))
                        line.Tiles.Add(new PlacedTile { Pos = cell, Tile = tile.Tile });
                foreach (PlacedObject obj in item.Objects)
                {
                    PlacedObject moved = obj.MovedBy(cell);
                    if (!Footprint(moved).Contains(player)) line.Objects.Add(moved);
                }
            }
            int skipped;
            return Paste(line, int2.zero, out skipped, true);
        }

        /// Removes what is built on the given cells, including large objects that only partly cover them.
        public Edit EraseAlong(List<int2> cells, int2 player, out int kept)
        {
            int2 min = new int2(int.MaxValue, int.MaxValue);
            int2 max = new int2(int.MinValue, int.MinValue);
            foreach (int2 cell in cells) Grow(ref min, ref max, cell);
            HashSet<int2> wanted = new HashSet<int2>(cells);
            AreaContent area = Read(min - 6, max + 6, true);

            Edit edit = new Edit();
            foreach (PlacedTile tile in area.Tiles)
                if (wanted.Contains(tile.Pos) && (tile.Tile.tileType != TileType.bridge || !tile.Pos.Equals(player))) edit.RemovedTiles.Add(tile);
            foreach (PlacedObject obj in area.Objects)
                if (Footprint(obj).Exists(wanted.Contains)) edit.RemovedObjects.Add(obj);
            Apply(edit, false, out kept);
            return edit;
        }

        // Walls and bridges the way a player may place them. Copied areas never contain walls.
        static bool FitsByHand(TileType type, List<TileCD> here, bool occupied)
        {
            if (type == TileType.bridge)
                return here.Exists(t => t.tileType == TileType.water || t.tileType == TileType.pit);
            if (type == TileType.wall)
                return !occupied && !here.Exists(t => IsBuilt(t.tileType) && t.tileType != TileType.floor);
            return true;
        }

        public Edit Paste(AreaContent clip, int2 offset, out int skipped, bool byHand = false)
        {
            skipped = 0;
            Edit edit = new Edit();
            if (clip.Tiles.Count == 0 && clip.Objects.Count == 0) return edit;

            int2 min = new int2(int.MaxValue, int.MaxValue);
            int2 max = new int2(int.MinValue, int.MinValue);
            foreach (PlacedTile tile in clip.Tiles) Grow(ref min, ref max, tile.Pos + offset);
            foreach (PlacedObject obj in clip.Objects)
                foreach (int2 cell in Footprint(obj)) Grow(ref min, ref max, cell + offset);

            // Large objects are anchored outside the cells they cover, so look a little further out.
            AreaContent existing = Read(min - 6, max + 6, false);
            Dictionary<int2, List<TileCD>> tilesAt = new Dictionary<int2, List<TileCD>>();
            foreach (PlacedTile tile in existing.Tiles)
            {
                List<TileCD> list;
                if (!tilesAt.TryGetValue(tile.Pos, out list)) tilesAt[tile.Pos] = list = new List<TileCD>();
                list.Add(tile.Tile);
            }
            HashSet<int2> occupied = new HashSet<int2>();
            foreach (PlacedObject obj in existing.Objects)
                foreach (int2 cell in Footprint(obj)) occupied.Add(cell);

            HashSet<int2> newSurface = new HashSet<int2>();
            foreach (PlacedTile tile in clip.Tiles)
                if (tile.Tile.tileType == TileType.bridge) newSurface.Add(tile.Pos + offset);

            foreach (PlacedTile tile in clip.Tiles)
            {
                int2 pos = tile.Pos + offset;
                List<TileCD> here;
                tilesAt.TryGetValue(pos, out here);
                if (!CanBuildOn(here, newSurface.Contains(pos))
                    || byHand && !FitsByHand(tile.Tile.tileType, here, occupied.Contains(pos)))
                {
                    skipped++;
                    continue;
                }
                bool alreadyThere = false;
                foreach (TileCD old in here)
                {
                    if (old.tileType != tile.Tile.tileType) continue;
                    if (old.tileset == tile.Tile.tileset) alreadyThere = true;
                    else edit.RemovedTiles.Add(new PlacedTile { Pos = pos, Tile = old });
                }
                if (!alreadyThere) edit.AddedTiles.Add(new PlacedTile { Pos = pos, Tile = tile.Tile });
            }

            foreach (PlacedObject source in clip.Objects)
            {
                PlacedObject obj = source.MovedBy(offset);
                bool free = true;
                List<int2> cells = Footprint(obj);
                foreach (int2 cell in cells)
                {
                    List<TileCD> here;
                    tilesAt.TryGetValue(cell, out here);
                    if (occupied.Contains(cell) || !CanBuildOn(here, newSurface.Contains(cell))) free = false;
                }
                if (!free)
                {
                    skipped++;
                    continue;
                }
                edit.AddedObjects.Add(obj);
                // Pasting keeps overlaps that were in the copy; dragging must not create any.
                if (byHand) occupied.UnionWith(cells);
            }

            int ignored;
            Apply(edit, false, out ignored);
            return edit;
        }

        /// Mirrors a copied area left-right, then turns it clockwise in quarter turns, around the world origin.
        public AreaContent Transform(AreaContent clip, bool mirror, int turns)
        {
            AreaContent result = new AreaContent();
            foreach (PlacedTile tile in clip.Tiles)
                result.Tiles.Add(new PlacedTile { Pos = AreaContent.TransformCell(tile.Pos, mirror, turns), Tile = tile.Tile });

            foreach (PlacedObject obj in clip.Objects)
            {
                // Objects are anchored at a corner, so line up the covered cells rather than the anchors.
                PlacedObject turned = obj.Transformed(mirror, turns);
                int2 target = AreaContent.TransformCell(DoubledCenter(obj), mirror, turns);
                int2 shift = target - DoubledCenter(turned);
                // Shifting right floors, so odd leftovers of objects that cannot turn always go the same way.
                result.Objects.Add(turned.MovedBy(new int2(shift.x >> 1, shift.y >> 1)));
            }
            return result;
        }

        /// Drops objects this game does not have, for example from a removed mod. Returns how many.
        public int RemoveUnknown(AreaContent content)
        {
            var bank = databaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            return content.Objects.RemoveAll(obj =>
            {
                ref PugDatabase.EntityObjectInfo info = ref PugDatabase.GetEntityObjectInfo(obj.Data.objectID, bank, obj.Data.variation);
                return info.objectID == ObjectID.None || info.objectType != ObjectType.PlaceablePrefab;
            });
        }

        int2 DoubledCenter(PlacedObject obj)
        {
            List<int2> cells = Footprint(obj);
            return cells[0] + cells[cells.Count - 1];
        }

        /// Removes everything built in the area. Objects holding items stay and are not part of the result.
        public Edit Clear(int2 min, int2 max, out int kept)
        {
            AreaContent area = Read(min, max, true);
            Edit edit = new Edit();
            edit.RemovedTiles.AddRange(area.Tiles);
            edit.RemovedObjects.AddRange(area.Objects);

            // Large objects anchored outside the area can still stand on a bridge inside it.
            HashSet<string> inside = new HashSet<string>();
            foreach (PlacedObject obj in area.Objects) inside.Add(obj.Key);
            List<PlacedObject> outside = Read(min - 6, max + 6, true).Objects;
            outside.RemoveAll(obj => inside.Contains(obj.Key));
            KeepBridgesUnder(outside, edit.RemovedTiles);
            Apply(edit, false, out kept);
            return edit;
        }

        static void Grow(ref int2 min, ref int2 max, int2 cell)
        {
            min = math.min(min, cell);
            max = math.max(max, cell);
        }

        static bool CanBuildOn(List<TileCD> tiles, bool bridged)
        {
            if (tiles == null) return false;
            bool surface = bridged;
            bool hole = false;
            foreach (TileCD tile in tiles)
            {
                switch (tile.tileType)
                {
                    case TileType.wall:
                    case TileType.greatWall:
                    case TileType.thinWall:
                    case TileType.bigRoot:
                    case TileType.ancientCrystal:
                    case TileType.chrysalis:
                    case TileType.immune:
                        return false;
                    case TileType.bridge:
                        surface = true;
                        break;
                    case TileType.water:
                    case TileType.pit:
                        hole = true;
                        break;
                }
            }
            return surface || !hole;
        }

        List<int2> Footprint(PlacedObject obj)
        {
            List<int2> cells = new List<int2>();
            var bank = databaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            ref PugDatabase.EntityObjectInfo info = ref PugDatabase.GetEntityObjectInfo(obj.Data.objectID, bank, obj.Data.variation);
            int2 size = info.prefabTileSize;
            int2 corner = info.prefabCornerOffset;
            if (obj.HasDirection) obj.Direction.GetPrefabOffsetAndTileSize(info.prefabCornerOffset, info.prefabTileSize, out corner, out size);
            size = math.max(size, new int2(1, 1));
            int2 origin = new int2(Mathf.RoundToInt(obj.Position.x), Mathf.RoundToInt(obj.Position.z)) + corner;
            for (int x = 0; x < size.x; x++)
                for (int y = 0; y < size.y; y++)
                    cells.Add(origin + new int2(x, y));
            return cells;
        }

        /// Applies an edit, or takes it back when reverse is true. Objects that had to stay are
        /// dropped from the edit, otherwise the opposite step would place a second copy on top.
        public void Apply(Edit edit, bool reverse, out int kept)
        {
            List<PlacedTile> tilesOut = reverse ? edit.AddedTiles : edit.RemovedTiles;
            List<PlacedTile> tilesIn = reverse ? edit.RemovedTiles : edit.AddedTiles;
            List<PlacedObject> objectsOut = reverse ? edit.AddedObjects : edit.RemovedObjects;
            List<PlacedObject> objectsIn = reverse ? edit.RemovedObjects : edit.AddedObjects;

            world.EntityManager.CompleteAllTrackedJobs();
            HashSet<PlacedObject> stayed = Destroy(objectsOut);
            objectsOut.RemoveAll(stayed.Contains);
            KeepBridgesUnder(stayed, tilesOut);
            kept = stayed.Count;

            DynamicBuffer<TileUpdateBuffer> buffer = tileUpdateQuery.GetSingletonBuffer<TileUpdateBuffer>();
            foreach (PlacedTile tile in tilesOut)
                buffer.Add(new TileUpdateBuffer { command = TileUpdateBuffer.Command.Remove, position = tile.Pos, tile = tile.Tile });
            foreach (PlacedTile tile in tilesIn)
                buffer.Add(new TileUpdateBuffer { command = TileUpdateBuffer.Command.Add, position = tile.Pos, tile = tile.Tile });

            // Creating entities invalidates the buffer above, so it comes last.
            foreach (PlacedObject obj in objectsIn) Create(obj);
        }

        // The game destroys objects that lose the bridge they stand on.
        void KeepBridgesUnder(IEnumerable<PlacedObject> objects, List<PlacedTile> removing)
        {
            HashSet<int2> cells = new HashSet<int2>();
            foreach (PlacedObject obj in objects) cells.UnionWith(Footprint(obj));
            if (cells.Count > 0) removing.RemoveAll(tile => tile.Tile.tileType == TileType.bridge && cells.Contains(tile.Pos));
        }

        void Create(PlacedObject obj)
        {
            EntityManager em = world.EntityManager;
            var bank = databaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            int amount = math.max(1, obj.Data.amount);
            Vector3 position = new Vector3(obj.Position.x, obj.Position.y, obj.Position.z);
            Entity entity = EntityUtility.CreateEntity(world, position, obj.Data.objectID, amount, bank, obj.Data.variation);
            if (entity == Entity.Null) return;

            ObjectDataCD data = em.GetComponentData<ObjectDataCD>(entity);
            data.objectID = obj.Data.objectID;
            data.variation = obj.Data.variation;
            em.SetComponentData(entity, data);
            em.SetComponentData(entity, LocalTransform.FromPositionRotation(obj.Position, obj.Rotation));
            if (obj.HasDirection && em.HasComponent<DirectionCD>(entity)) em.SetComponentData(entity, obj.Direction);
            if (obj.HasColor && em.HasComponent<PaintableObjectCD>(entity)) em.SetComponentData(entity, obj.Color);
        }

        /// Returns the objects that were left alone because they hold items.
        HashSet<PlacedObject> Destroy(List<PlacedObject> targets)
        {
            HashSet<PlacedObject> kept = new HashSet<PlacedObject>();
            if (targets.Count == 0) return kept;
            Dictionary<string, Stack<PlacedObject>> wanted = new Dictionary<string, Stack<PlacedObject>>();
            foreach (PlacedObject target in targets)
            {
                Stack<PlacedObject> same;
                if (!wanted.TryGetValue(target.Key, out same)) wanted[target.Key] = same = new Stack<PlacedObject>();
                same.Push(target);
            }

            EntityManager em = world.EntityManager;
            NativeArray<Entity> entities = objectQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                Entity entity = entities[i];
                if (em.GetComponentData<ObjectTypeCD>(entity).Value != ObjectType.PlaceablePrefab) continue;
                PlacedObject probe = new PlacedObject
                {
                    Data = em.GetComponentData<ObjectDataCD>(entity),
                    Position = em.GetComponentData<LocalTransform>(entity).Position
                };
                Stack<PlacedObject> left;
                if (!wanted.TryGetValue(probe.Key, out left) || left.Count == 0) continue;
                PlacedObject match = left.Pop();

                if (HoldsItems(entity) || !em.HasComponent<EntityDestroyedCD>(entity))
                {
                    kept.Add(match);
                    continue;
                }
                if (em.HasComponent<DontDropSelfCD>(entity)) em.SetComponentEnabled<DontDropSelfCD>(entity, true);
                if (em.HasComponent<DontDropLootCD>(entity)) em.SetComponentEnabled<DontDropLootCD>(entity, true);
                em.SetComponentEnabled<EntityDestroyedCD>(entity, true);
            }
            entities.Dispose();
            return kept;
        }

        bool HoldsItems(Entity entity)
        {
            EntityManager em = world.EntityManager;
            if (!em.HasBuffer<ContainedObjectsBuffer>(entity)) return false;
            DynamicBuffer<ContainedObjectsBuffer> items = em.GetBuffer<ContainedObjectsBuffer>(entity, true);
            for (int i = 0; i < items.Length; i++)
                if (items[i].objectID != ObjectID.None) return true;
            return false;
        }

        public static Edit Difference(AreaContent before, AreaContent after)
        {
            Edit edit = new Edit();
            HashSet<PlacedTile> old = new HashSet<PlacedTile>(before.Tiles);
            HashSet<PlacedTile> now = new HashSet<PlacedTile>(after.Tiles);
            foreach (PlacedTile tile in after.Tiles) if (!old.Contains(tile)) edit.AddedTiles.Add(tile);
            foreach (PlacedTile tile in before.Tiles) if (!now.Contains(tile)) edit.RemovedTiles.Add(tile);

            HashSet<string> oldKeys = new HashSet<string>();
            HashSet<string> newKeys = new HashSet<string>();
            foreach (PlacedObject obj in before.Objects) oldKeys.Add(obj.Key);
            foreach (PlacedObject obj in after.Objects) newKeys.Add(obj.Key);
            foreach (PlacedObject obj in after.Objects) if (!oldKeys.Contains(obj.Key)) edit.AddedObjects.Add(obj);
            foreach (PlacedObject obj in before.Objects) if (!newKeys.Contains(obj.Key)) edit.RemovedObjects.Add(obj);
            return edit;
        }

        // ---------- view distance ----------

        /// The server only sends objects within 21x14 tiles of the camera. Widen that for placed
        /// objects so machines near the edge stay visible while zoomed out.
        public void WidenSync(float2 center, float2 halfView)
        {
            float2 edge = math.max(halfView - new float2(15f, 8f) + 4f, new float2(6f, 6f));
            OverrideClientSyncDistanceCD value = new OverrideClientSyncDistanceCD
            {
                SyncAtDistanceToScreenEdge = edge,
                CenterOffsetFromPosition = new float2(0.5f, 0.5f)
            };
            EntityManager em = world.EntityManager;
            em.CompleteAllTrackedJobs();

            widened.RemoveWhere(e => !em.Exists(e) || !em.HasComponent<OverrideClientSyncDistanceCD>(e));
            foreach (Entity entity in widened) em.SetComponentData(entity, value);

            NativeArray<Entity> entities = syncQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                Entity entity = entities[i];
                if (em.GetComponentData<ObjectTypeCD>(entity).Value != ObjectType.PlaceablePrefab) continue;
                float2 distance = math.abs(em.GetComponentData<LocalTransform>(entity).Position.xz - center);
                if (distance.x > halfView.x + 16f || distance.y > halfView.y + 16f) continue;
                em.AddComponentData(entity, value);
                widened.Add(entity);
            }
            entities.Dispose();
        }

        public void RestoreSync()
        {
            if (widened.Count == 0) return;
            EntityManager em = world.EntityManager;
            foreach (Entity entity in widened)
                if (em.Exists(entity) && em.HasComponent<OverrideClientSyncDistanceCD>(entity))
                    em.RemoveComponent<OverrideClientSyncDistanceCD>(entity);
            widened.Clear();
        }
    }
}
