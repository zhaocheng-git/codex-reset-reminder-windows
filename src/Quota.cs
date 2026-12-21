using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace ResetWatch
{
    internal sealed class Allowance
    {
        public int Minutes;
        public double Used;
        public DateTimeOffset? Reset;
        public DateTimeOffset Observed;
    }

    internal static class Quota
    {
        const int MaxFiles = 32;
        const int BlockSize = 256 * 1024;
        const int MaxEvent = 64 * 1024;
        const int Lookback = 8 * 1024 * 1024;
        static readonly object Gate = new object();
        static readonly DateTimeOffset Epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = MaxEvent, RecursionLimit = 32 };

        sealed class Entry
        {
            public long Size;
            public DateTime Modified;
            public Allowance[] Values;
        }

        static Dictionary<string, Entry> cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public static Allowance[] Read()
        {
            lock (Gate)
            {
                try
                {
                    string home = Environment.GetEnvironmentVariable("CODEX_HOME");
                    if (String.IsNullOrWhiteSpace(home))
                        home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                    var root = new DirectoryInfo(Path.Combine(home, "sessions"));
                    var files = new List<FileInfo>();
                    Collect(root, files);
                    var next = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                    Allowance[] best = null;
                    byte[] buffer = null;
                    foreach (var f in files.OrderByDescending(x => x.LastWriteTimeUtc).Take(MaxFiles))
                    {
                        try
                        {
                            Entry item;
                            if (!cache.TryGetValue(f.FullName, out item) ||
                                item.Size != f.Length || item.Modified != f.LastWriteTimeUtc)
                            {
                                if (buffer == null) buffer = new byte[BlockSize];
                                item = new Entry { Size = f.Length, Modified = f.LastWriteTimeUtc, Values = Tail(f, buffer) };
                            }
                            next[f.FullName] = item;
                            if (item.Values != null && (best == null || item.Values[0].Observed > best[0].Observed))
                                best = item.Values;
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        catch (System.Security.SecurityException) { }
                    }
                    cache = next;
                    // Never combine two snapshots. Different sessions can belong to different accounts.
                    if (best != null)
                        return best.Select(x => new Allowance { Minutes = x.Minutes, Used = x.Used, Reset = x.Reset, Observed = x.Observed }).ToArray();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
                return new Allowance[0];
            }
        }

        static void Collect(DirectoryInfo dir, List<FileInfo> files)
        {
            try
            {
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
                foreach (var f in dir.EnumerateFiles("rollout-*.jsonl"))
                    if ((f.Attributes & FileAttributes.ReparsePoint) == 0 && f.Length > 0 &&
                        f.Extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)) files.Add(f);
                foreach (var child in dir.EnumerateDirectories()) Collect(child, files);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        static Allowance[] Tail(FileInfo file, byte[] buffer)
        {
            using (var s = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long length = s.Length;
                long floor = Math.Max(0L, length - Lookback);
                long end = length;
                // Rollouts are append-only. Overlap covers an entire event split across two reads.
                while (end > floor)
                {
                    long start = Math.Max(floor, end - BlockSize);
                    int count = (int)(end - start);
                    s.Position = start;
                    for (int done = 0; done < count; )
                    {
                        int n = s.Read(buffer, done, count - done);
                        if (n == 0) return null;
                        done += n;
                    }
                    int p = 0;
                    Allowance[] best = null;
                    while (p < count)
                    {
                        int e = Array.IndexOf(buffer, (byte)10, p, count - p);
                        if (e < 0)
                        {
                            if (end < length) break;
                            e = count;
                        }
                        if ((p > 0 || start == 0) && e - p <= MaxEvent && e - p >= 64 && ContainsTokenCount(buffer, p, e))
                        {
                            var row = Parse(Encoding.UTF8.GetString(buffer, p, e - p).TrimStart('\uFEFF'));
                            if (row != null && (best == null || row[0].Observed >= best[0].Observed)) best = row;
                        }
                        p = e + 1;
                    }
                    if (best != null || start == floor) return best;
                    end = start + MaxEvent + 2;
                }
                return null;
            }
        }

        static readonly byte[] Tag = Encoding.ASCII.GetBytes("\"token_count\"");
        static bool ContainsTokenCount(byte[] data, int begin, int end)
        {
            for (int i = begin; i <= end - Tag.Length; i++)
            {
                if (data[i] != Tag[0]) continue;
                int j = 1;
                while (j < Tag.Length && data[i + j] == Tag[j]) j++;
                if (j == Tag.Length) return true;
            }
            return false;
        }

        static object Get(Dictionary<string, object> d, string key)
        {
            object value;
            return d != null && d.TryGetValue(key, out value) ? value : null;
        }

        static Allowance[] Parse(string line)
        {
            Dictionary<string, object> row;
            try { row = Json.DeserializeObject(line) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (FormatException) { return null; }
            catch (OverflowException) { return null; }
            if (Get(row, "type") as string != "event_msg") return null;
            var payload = Get(row, "payload") as Dictionary<string, object>;
            if (Get(payload, "type") as string != "token_count") return null;
            var limits = Get(payload, "rate_limits") as Dictionary<string, object>;
            if (limits == null) return null;
            object id = Get(limits, "limit_id");
            if (id != null && !String.Equals(id as string, "codex", StringComparison.OrdinalIgnoreCase)) return null;
            DateTimeOffset ts;
            if (!DateTimeOffset.TryParse(Get(row, "timestamp") as string, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out ts)) return null;

            var result = new List<Allowance>(2);
            foreach (var key in new[] { "primary", "secondary" })
            {
                var window = Get(limits, key) as Dictionary<string, object>;
                if (window == null) continue;
                int minutes;
                double used;
                if (!Int32.TryParse(Convert.ToString(Get(window, "window_minutes"), CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) ||
                    (minutes != 300 && minutes != 10080) || result.Any(x => x.Minutes == minutes)) continue;
                if (!Double.TryParse(Convert.ToString(Get(window, "used_percent"), CultureInfo.InvariantCulture),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out used) ||
                    Double.IsNaN(used) || used < 0 || used > 100) continue;
                long unix;
                DateTimeOffset? reset = null;
                if (Int64.TryParse(Convert.ToString(Get(window, "resets_at"), CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out unix) && unix > 0 && unix <= 253402300799L)
                    reset = Epoch.AddSeconds(unix);
                result.Add(new Allowance { Minutes = minutes, Used = used, Reset = reset, Observed = ts });
            }
            return result.Count == 0 ? null : result.OrderBy(x => x.Minutes).ToArray();
        }
    }
}
