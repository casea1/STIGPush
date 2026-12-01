using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace StigGpoManager.Core
{
    /// <summary>One entry of a Registry.pol file.</summary>
    public sealed class PolEntry
    {
        public string Key { get; set; }
        public string ValueName { get; set; }
        /// <summary>REG_SZ = 1, REG_EXPAND_SZ = 2, REG_BINARY = 3, REG_DWORD = 4, REG_MULTI_SZ = 7, REG_QWORD = 11.</summary>
        public int Type { get; set; }
        public byte[] Data { get; set; } = new byte[0];

        /// <summary>A "**del.X" / "**delvals." marker rather than a value.</summary>
        public bool IsDeleteMarker => (ValueName ?? "").StartsWith("**", StringComparison.Ordinal);

        public object TypedValue
        {
            get
            {
                switch (Type)
                {
                    case 1: case 2: return Encoding.Unicode.GetString(Data).TrimEnd('\0');
                    case 4: return Data.Length >= 4 ? BitConverter.ToUInt32(Data, 0) : 0u;
                    case 11: return Data.Length >= 8 ? BitConverter.ToUInt64(Data, 0) : 0ul;
                    case 7: return Encoding.Unicode.GetString(Data).TrimEnd('\0').Split('\0');
                    default: return Data;
                }
            }
        }

        public string TypeName
        {
            get
            {
                switch (Type)
                {
                    case 1: return "String"; case 2: return "ExpandString"; case 3: return "Binary";
                    case 4: return "DWord"; case 7: return "MultiString"; case 11: return "QWord";
                    default: return "Unknown";
                }
            }
        }

        public bool SameAs(PolEntry o) =>
            o != null && string.Equals(Key, o.Key, StringComparison.OrdinalIgnoreCase) && string.Equals(ValueName ?? "", o.ValueName ?? "", StringComparison.OrdinalIgnoreCase)
            && Type == o.Type && Data.SequenceEqual(o.Data);

        public override string ToString() => $"{Key}\\{ValueName} ({TypeName}) = {(TypedValue is string[] a ? string.Join("; ", a) : TypedValue is byte[] b ? BitConverter.ToString(b) : TypedValue)}";
    }

    /// <summary>Reads and writes the PReg format (header "PReg", version 1, then [key;value;type;size;data] in UTF-16LE).</summary>
    public static class RegistryPol
    {
        private static readonly byte[] Header = { 0x50, 0x52, 0x65, 0x67, 1, 0, 0, 0 };

        public static List<PolEntry> Parse(byte[] bytes)
        {
            var list = new List<PolEntry>();
            if (bytes == null || bytes.Length < 8) return list;
            if (!bytes.Take(4).SequenceEqual(Header.Take(4))) throw new FormatException("Not a Registry.pol file.");
            int p = 8;
            while (p + 2 <= bytes.Length)
            {
                if (Char(bytes, p) != '[') { p += 2; continue; }
                p += 2;
                var key = ReadString(bytes, ref p);
                var value = ReadString(bytes, ref p);
                int type = BitConverter.ToInt32(bytes, p); p += 4; p += 2; // ';'
                int size = BitConverter.ToInt32(bytes, p); p += 4; p += 2; // ';'
                var data = new byte[Math.Max(0, Math.Min(size, bytes.Length - p))];
                Array.Copy(bytes, p, data, 0, data.Length); p += size;
                p += 2; // ']'
                list.Add(new PolEntry { Key = key, ValueName = value, Type = type, Data = data });
            }
            return list;
        }

        public static byte[] Write(IEnumerable<PolEntry> entries)
        {
            using (var ms = new MemoryStream())
            {
                ms.Write(Header, 0, Header.Length);
                foreach (var e in entries)
                {
                    W(ms, "["); W(ms, e.Key + "\0"); W(ms, ";"); W(ms, (e.ValueName ?? "") + "\0"); W(ms, ";");
                    ms.Write(BitConverter.GetBytes(e.Type), 0, 4); W(ms, ";");
                    ms.Write(BitConverter.GetBytes(e.Data.Length), 0, 4); W(ms, ";");
                    ms.Write(e.Data, 0, e.Data.Length); W(ms, "]");
                }
                return ms.ToArray();
            }
        }

        private static void W(Stream s, string t) { var b = Encoding.Unicode.GetBytes(t); s.Write(b, 0, b.Length); }
        private static char Char(byte[] b, int p) => (char)(b[p] | (b[p + 1] << 8));

        private static string ReadString(byte[] b, ref int p)
        {
            var sb = new StringBuilder();
            while (p + 1 < b.Length)
            {
                var c = Char(b, p); p += 2;
                if (c == '\0') { if (p + 1 < b.Length && Char(b, p) == ';') p += 2; break; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        public static PolEntry Dword(string key, string value, uint v) => new PolEntry { Key = key, ValueName = value, Type = 4, Data = BitConverter.GetBytes(v) };
        public static PolEntry Sz(string key, string value, string v) => new PolEntry { Key = key, ValueName = value, Type = 1, Data = Encoding.Unicode.GetBytes(v + "\0") };
    }
}
