using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PugMod;
using PugTilemap;
using Unity.Mathematics;
using Unity.Transforms;

namespace CircuitBuilderTools
{
    /// Saved circuits: one text file each, in the folder the game gives mods for their own files.
    public static class CircuitFiles
    {
        const string Folder = "CircuitBuilderTools";
        const string Extension = ".circuit";
        const string Header = "CoreKeeperCircuit 1";
        const int MaxNameLength = 40;

        static string PathOf(string name)
        {
            return Folder + "/" + name + Extension;
        }

        /// Drops what Windows does not allow in a file name. Empty when nothing usable is left.
        public static string CleanName(string name)
        {
            StringBuilder clean = new StringBuilder();
            foreach (char c in name)
                if (!char.IsControl(c) && "\\/:*?\"<>|".IndexOf(c) < 0) clean.Append(c);
            string result = clean.ToString();
            if (result.Length > MaxNameLength) result = result.Substring(0, MaxNameLength);
            return result.Trim(' ', '.');
        }

        public static bool Exists(string name)
        {
            return API.ConfigFilesystem.FileExists(PathOf(name));
        }

        /// Newest first.
        public static List<string> List()
        {
            List<string> names = new List<string>();
            if (!API.ConfigFilesystem.DirectoryExists(Folder)) return names;
            Dictionary<string, DateTime> times = new Dictionary<string, DateTime>();
            foreach (string path in API.ConfigFilesystem.GetFiles(Folder))
            {
                if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) continue;
                int start = path.LastIndexOf('/') + 1;
                string name = path.Substring(start, path.Length - start - Extension.Length);
                if (!Exists(name)) continue;
                names.Add(name);
                times[name] = API.ConfigFilesystem.GetFileTime(PathOf(name));
            }
            names.Sort((a, b) => times[b].CompareTo(times[a]));
            return names;
        }

        /// The game only logs write errors, so read the file back to know whether it was saved.
        public static bool Save(string name, AreaContent content, int2 min, int2 max)
        {
            if (!API.ConfigFilesystem.DirectoryExists(Folder)) API.ConfigFilesystem.CreateDirectory(Folder);
            string text = Write(content, min, max);
            API.ConfigFilesystem.Write(PathOf(name), Encoding.UTF8.GetBytes(text));
            return Exists(name) && Encoding.UTF8.GetString(API.ConfigFilesystem.Read(PathOf(name))) == text;
        }

        public static AreaContent Load(string name, out int2 size)
        {
            return Parse(Encoding.UTF8.GetString(API.ConfigFilesystem.Read(PathOf(name))), out size);
        }

        // ---------- format: one tile or object per line, positions relative to the lower left cell ----------

        public static string Write(AreaContent content, int2 min, int2 max)
        {
            StringBuilder text = new StringBuilder();
            text.Append(Header).Append('\n');
            Line(text, "size", max.x - min.x + 1, max.y - min.y + 1);
            foreach (PlacedTile tile in content.Tiles)
                Line(text, "tile", tile.Pos.x - min.x, tile.Pos.y - min.y, tile.Tile.tileset, (int)tile.Tile.tileType);
            foreach (PlacedObject obj in content.Objects)
            {
                float4 r = obj.Rotation.value;
                float3 d = obj.Direction.direction;
                Line(text, "object", (int)obj.Data.objectID, obj.Data.variation, obj.Data.amount,
                    obj.Position.x - min.x, obj.Position.y, obj.Position.z - min.y, r.x, r.y, r.z, r.w, obj.FirstFacing,
                    obj.HasDirection ? 1 : 0, d.x, d.y, d.z, obj.Direction.rotationIconOffset,
                    obj.HasColor ? 1 : 0, (int)obj.Color.color);
            }
            return text.ToString();
        }

        static void Line(StringBuilder text, string kind, params IFormattable[] values)
        {
            text.Append(kind);
            foreach (IFormattable value in values)
                text.Append(' ').Append(value.ToString(value is float ? "R" : null, CultureInfo.InvariantCulture));
            text.Append('\n');
        }

        /// Throws FormatException when the text is not a circuit.
        public static AreaContent Parse(string text, out int2 size)
        {
            string[] lines = text.Replace("\r", "").Split('\n');
            if (lines[0].TrimStart('\uFEFF') != Header) throw new FormatException("not a circuit file");
            AreaContent content = new AreaContent();
            size = int2.zero;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                string[] p = lines[i].Split(' ');
                if (p[0] == "size" && p.Length == 3)
                {
                    size = new int2(Int(p[1]), Int(p[2]));
                    if (math.any(size < 1) || math.any(size > BuilderToolsMod.MaxSelection)) throw new FormatException("bad size");
                }
                else if (p[0] == "tile" && p.Length == 5)
                {
                    PlacedTile tile = new PlacedTile { Pos = new int2(Int(p[1]), Int(p[2])) };
                    tile.Tile.tileset = Int(p[3]);
                    tile.Tile.tileType = (TileType)Int(p[4]);
                    if (math.any(tile.Pos < 0) || math.any(tile.Pos >= size)) throw new FormatException("tile outside the area");
                    if (!WorldEditor.IsBuilt(tile.Tile.tileType)) throw new FormatException("tile type not allowed");
                    content.Tiles.Add(tile);
                }
                else if (p[0] == "object" && p.Length == 19)
                {
                    PlacedObject obj = new PlacedObject();
                    obj.Data.objectID = (ObjectID)Int(p[1]);
                    obj.Data.variation = Int(p[2]);
                    obj.Data.amount = Int(p[3]);
                    obj.Position = new float3(Float(p[4]), Float(p[5]), Float(p[6]));
                    obj.Rotation = new quaternion(Float(p[7]), Float(p[8]), Float(p[9]), Float(p[10]));
                    obj.FirstFacing = Int(p[11]);
                    obj.HasDirection = Int(p[12]) == 1;
                    obj.Direction.direction = new float3(Float(p[13]), Float(p[14]), Float(p[15]));
                    obj.Direction.rotationIconOffset = Int(p[16]);
                    obj.HasColor = Int(p[17]) == 1;
                    obj.Color.color = (PaintableColor)Int(p[18]);
                    // Large objects can be anchored a little outside after a turn or mirror.
                    if (math.any(obj.Position.xz < -16f) || math.any(obj.Position.xz > (float2)size + 16f)) throw new FormatException("object outside the area");
                    content.Objects.Add(obj);
                }
                else throw new FormatException("line " + (i + 1));
            }
            if (size.x == 0) throw new FormatException("no size");
            return content;
        }

        static int Int(string text)
        {
            return int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        static float Float(string text)
        {
            float value = float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (float.IsNaN(value) || float.IsInfinity(value)) throw new FormatException("bad number");
            return value;
        }
    }
}
