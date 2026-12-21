using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace ResetWatch
{
    internal sealed class Report
    {
        internal string Id, Url, Original, Source, Type, State, Text, Revision, Plans;
        internal DateTimeOffset Published;
        internal DateTimeOffset? Start, End, Confirmed;
        internal string Kind;
        internal bool Rolling;
        internal bool Active(DateTimeOffset now)
        {
            return State == "pending" && Published <= now &&
                (End.HasValue ? End.Value > now : now < Published.AddDays(7));
        }
        internal string Category { get { return Type == "banked" ? "重置券" : "临时重置"; } }
        internal string Marker { get { return (Original ?? Url) + "|" + Type; } }
        internal string Signature { get { return State + ":" + Kind + ":" + (End.HasValue ? End.Value.UtcTicks.ToString() : "-"); } }
        internal DateTimeOffset? Target(DateTimeOffset now) { return Start > now ? Start : End; }
        internal string Label(DateTimeOffset now)
        {
            if (Confirmed.HasValue) return "已确认发放";
            if (!Active(now)) return "已过期，未确认";
            switch (Kind) {
                case "day": return Start > now ? "距预告日开始（估算）" : "距预告日结束（估算）";
                case "by": return "距预告截止时间";
                case "around": return "距预计时间";
                case "exact": return "距预告时间";
                default: return Rolling ? "发放中，尚未确认" : "时间待定";
            }
        }
        internal string Detail(DateTimeOffset now)
        {
            if (Confirmed.HasValue) return Local(Confirmed.Value) + " 发布确认消息";
            if (Kind == "day") return Local(Start.Value) + " – " + Local(End.Value) + "  估算";
            if (!End.HasValue) return "未公布具体时间";
            return Local(End.Value) + (Kind == "by" ? " 前" : Kind == "around" ? " 左右" : "");
        }
        internal static string Local(DateTimeOffset value) { return value.LocalDateTime.ToString("MM/dd HH:mm"); }
    }

    internal sealed class Feed
    {
        internal List<Report> Items = new List<Report>();
        internal DateTimeOffset AsOf, Checked;
        internal bool Failed, Stale;
        internal bool Good { get { return Checked != default(DateTimeOffset) && !Failed && !Stale; } }
    }

    internal static class News
    {
        const int MaxLength = 2097152;
        static object Val(Obj d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v : null; }
        static string Str(Obj d, string key) { return Convert.ToString(Val(d,key), CultureInfo.InvariantCulture) ?? ""; }
        static Obj Sub(Obj d,string key) { return Val(d,key) as Obj; }
        static string En(Obj d,string key) { return Sub(d,key) == null ? Val(d,key) as string ?? "" : Str(Sub(d,key),"en"); }
        static IEnumerable<Obj> Many(object val)
        {
            if (val is Obj) yield return (Obj)val;
            var arr = val as object[];
            if (arr != null) foreach(var d in arr.OfType<Obj>()) yield return d;
        }
        static DateTimeOffset? Iso(string str)
        {
            DateTimeOffset time;
            if (!Regex.IsMatch(str,@"^20\d\d-\d\d-\d\d[T ]\d\d:\d\d") ||
                !DateTimeOffset.TryParse(str,CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,out time)) return null;
            return time;
        }
        internal static string SafeLink(string raw)
        {
            var m = Regex.Match(raw ?? "",@"\Ahttps://(?:www\.)?(?:twitter|x)\.com/(thsottiaux|OpenAI|OpenAIDevs|OpenAICodex)/status/([0-9]{10,23})(?:[/?#][^\s]*)?\z",RegexOptions.IgnoreCase);
            return m.Success ? "https://x.com/" + m.Groups[1].Value.ToLowerInvariant() + "/status/" + m.Groups[2].Value : null;
        }
        static string Clean(string value)
        {
            value = WebUtility.HtmlDecode(value ?? "");
            value = Regex.Replace(value,@"https?://\S+|[\p{Cf}\p{Cc}]", " ");
            return Regex.Replace(value,@"\s+"," ").Trim();
        }
        internal static Feed Parse(string raw,bool org, DateTimeOffset now)
        {
            var data = new JavaScriptSerializer { MaxJsonLength=MaxLength,RecursionLimit=40 }.DeserializeObject(raw) as Obj;
            var f = new Feed();
            if (org) {
                if (!Str(data,"schemaVersion").StartsWith("1.") || !(Val(data,"events") is object[])) throw new InvalidDataException();
                f.AsOf = Iso(Str(data,"dataAsOf")) ?? Iso(Str(data,"generatedAt")) ?? DateTimeOffset.MinValue;
                foreach (var d in Many(Val(data,"events"))) {
                    var state = Str(d,"lifecycle");
                    var type = Str(d,"resetType");
                    var id = Str(d,"eventId");
                    if ((type != "automatic_global" && type != "banked") || Str(d,"verificationStatus")!="primary_verified" || id=="") continue;
                    var link = SafeLink(Str(d,"sourceUrl"));
                    if (link == null) continue;
                    var evidence = Many(Val(d,"evidence")).Where(x=>Str(x,"tier")=="primary" && Str(x,"verificationStatus")=="primary_verified" && SafeLink(Str(x,"sourceUrl"))!=null).ToList();
                    var announced = evidence.FirstOrDefault(x=>Str(x,"role")=="announcement") ?? evidence.FirstOrDefault(x=>Str(x,"role")=="rollout");
                    var done = evidence.FirstOrDefault(x=>Str(x,"role")=="confirmation");
                    var pub = Iso(Str(d,"announcementAt")) ?? Iso(Str(announced,"publishedAt"));
                    var confirmation = Iso(Str(d,"confirmedAt"));
                    var r = new Report { Type=type, Id=id, Url=link, Source="NextReset.org", Revision=Str(d,"revision"),
                        Original=SafeLink(Str(announced,"sourceUrl")), Text=Clean(Str(d,"targetWindowText")),
                        Plans=String.Join(" / ",(Val(d,"affectedPlans") as object[] ?? new object[0]).OfType<string>()) };
                    if (state=="confirmed") {
                        if (!confirmation.HasValue || confirmation>now || done==null) continue;
                        r.State="confirmed"; r.Confirmed=confirmation; r.Url=SafeLink(Str(done,"sourceUrl")); r.Published=pub ?? confirmation.Value;
                    } else if (pub.HasValue && pub<=now && announced!=null) {
                        r.Published=pub.Value;
                        r.Rolling=Str(announced,"role")=="rollout" || state.StartsWith("roll") || state=="in_progress";
                        if (state=="expired_unconfirmed") r.State="expired";
                        else if (Regex.IsMatch(state,@"^(announced|announcement|scheduled|pending|announced_pending|rollout|rollout_started|rolling_out|in_progress|active)$"))
                            r.State="pending";
                        else if (Regex.IsMatch(state,@"^(retracted|cancelled|canceled|corrected|superseded)$")) r.State="withdrawn";
                        else continue;
                        Pacific.Resolve(r.Published,r.Text,Str(d,"targetDay"),Iso(Str(d,"expectedAt")),out r.Start,out r.End,out r.Kind);
                    } else continue;
                    f.Items.Add(r);
                }
                if (f.Items.Count==0 || f.AsOf==DateTimeOffset.MinValue) throw new InvalidDataException();
            } else {
                if (data==null || (!data.ContainsKey("scheduled") && !data.ContainsKey("watch") && !data.ContainsKey("latest_update"))) throw new InvalidDataException();
                var meta=Sub(data,"meta");
                f.AsOf=Iso(Str(meta,"upstream_generated_at")) ?? Iso(Str(meta,"checked_at")) ?? DateTimeOffset.MinValue;
                f.Stale=Str(meta,"fresh")=="False" || Str(meta,"saved_snapshot")=="True";
                foreach (var field in new[]{"scheduled","watch","latest_update"}) foreach(var entry in Many(Val(data,field))) {
                    var d = Sub(entry,"event") ?? entry;
                    var link = SafeLink(Str(d,"sourceUrl"));
                    if (link==null || Str(d,"kind")=="compensation" || Str(d,"scope")=="targeted") continue;
                    var pub=Iso(Str(d,"announcedAt"));
                    if (!pub.HasValue) throw new InvalidDataException();
                    if (pub>now) continue;
                    string body=En(d,"sourceExcerpt");
                    if (body=="") body=En(d,"summary");
                    if (body=="") body=En(d,"title");
                    body=Clean(body);
                    if (body.Length>900) body=body.Substring(0,900);
                    if(Regex.IsMatch(body,@"(?i)\b(no (?:more )?resets?|not (?:have |be |going to |a )*reset|won.t (?:be )?reset|cancel(?:led|ed|ing|ling)?|retract(?:ed)?|fake reset)\b")) continue;
                    if (field=="latest_update" && !Regex.IsMatch(body,@"(?i)\b(?:reset(?:s)? (?:will|tomorrow|lands|coming|scheduled)|(?:will|going to|tomorrow,? we) reset|banked reset loading|(?:another|a) reset (?:by|on|at|is coming))\b")) continue;
                    var r = new Report { Type=Str(d,"kind")=="banked"?"banked":"automatic_global", Id=link, Url=link, Source="NextReset.net", Text=body,
                        Published=pub.Value, State="pending", Plans=Str(d,"scope") };
                    var when=Str(entry,"scheduledFor"); if (when=="") when=Str(d,"scheduledFor");
                    if (when!="" && when.Length!=10 && !Iso(when).HasValue) throw new InvalidDataException();
                    Pacific.Resolve(r.Published,body,when.Length==10 ? when : Str(d,"targetDay"),Iso(when),out r.Start,out r.End,out r.Kind);
                    if ((r.Active(now) || (r.End.HasValue && now>=r.End && now-r.End<TimeSpan.FromDays(2))) && !f.Items.Any(x=>x.Marker==r.Marker)) f.Items.Add(r);
                }
            }
            f.Stale |= (now - f.AsOf).TotalHours>24 || f.AsOf>now.AddMinutes(10);
            return f;
        }

        internal static List<Report> Combine(Feed org, Feed net, DateTimeOffset now)
        {
            var all = org.Items.GroupBy(x=>x.Id).Select(g=>g.OrderByDescending(x=>x.Revision.Length).ThenByDescending(x=>x.Revision).First()).ToList();
            foreach(var r in net.Items) {
                var existing=all.FirstOrDefault(x=>x.Marker==r.Marker || (x.Type==r.Type && x.Url==r.Url));
                if(existing==null) all.Add(r);
                else if(existing.State=="pending" && !existing.End.HasValue && r.End.HasValue && !net.Failed && !net.Stale) { all.Remove(existing); all.Add(r); }
            }
            return all.Where(x=>x.State!="withdrawn").OrderByDescending(x=>x.Active(now)).ThenByDescending(x=>x.Confirmed ?? x.Published).ToList();
        }

        static string Fetch(bool org)
        {
            var req=(HttpWebRequest)WebRequest.Create(org ? "https://nextreset.org/api/v1/events.json" : "https://nextreset.net/api/status");
            req.UserAgent="CodexResetReminder-Windows/1.0 (+https://nextreset.org/developers/)";
            req.Accept="application/json"; req.AllowAutoRedirect=false; req.UseDefaultCredentials=false;
            req.Timeout=12000; req.ReadWriteTimeout=12000; req.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
            using(var resp=(HttpWebResponse)req.GetResponse())
            using(var stream=resp.GetResponseStream())
            using(var b=new MemoryStream()) {
                if(resp.StatusCode!=HttpStatusCode.OK) throw new InvalidDataException();
                byte[] buf=new byte[8192]; int n;
                while((n=stream.Read(buf,0,buf.Length))>0) {
                    if(b.Length+n>MaxLength) throw new InvalidDataException();
                    b.Write(buf,0,n);
                }
                return Encoding.UTF8.GetString(b.ToArray()).TrimStart('\uFEFF');
            }
        }

        internal static Feed Read(string dir,bool org,bool online)
        {
            var cache=Path.Combine(dir,org ? "events.json" : "status.json");
            var result=new Feed();
            try {
                if (File.Exists(cache) && new FileInfo(cache).Length<=MaxLength) {
                    result=Parse(File.ReadAllText(cache),org,DateTimeOffset.UtcNow);
                    result.Checked=File.GetLastWriteTimeUtc(cache);
                }
            } catch(Exception) { result=new Feed(); }
            if (!online || (org && result.Checked<=DateTimeOffset.UtcNow && DateTimeOffset.UtcNow-result.Checked<TimeSpan.FromMinutes(5))) return result;
            try {
                var raw=Fetch(org);
                var f=Parse(raw,org,DateTimeOffset.UtcNow);
                if (result.AsOf>f.AsOf && !result.Stale) { result.Failed=true; return result; }
                f.Checked=DateTimeOffset.UtcNow;
                if (f.Stale && result.Good) { result.Failed=true; return result; }
                Storage.Write(cache,raw); return f;
            } catch(Exception) { result.Failed=true; return result; }
        }
    }
}
