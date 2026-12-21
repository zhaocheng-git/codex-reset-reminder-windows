using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;
using System.IO;
using System.Linq;
using System.Text;

namespace ResetWatch
{
    internal static class Storage
    {
        internal static string Dir=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"data");
        internal static bool Error;
        internal static void Write(string path,string content)
        {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var temp=path+".tmp";
                File.WriteAllText(temp,content,new UTF8Encoding(false));
                if(File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
            } catch(Exception) { Error=true; }
        }
        internal static Preferences Load()
        {
            try {
                var p=new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(Path.Combine(Dir,"settings.json")));
                if(p!=null && p.Sent!=null && Preferences.Choices.Contains(p.Lead)) return p;
            } catch(Exception) {}
            return new Preferences();
        }
    }
    internal sealed class Preferences
    {
        internal static readonly int[] Choices={0,5,15,30,60};
        public bool PublicAlerts=true, PersonalAlerts=true, Pin=false;
        public int Lead=15;
        public List<string> Sent=new List<string>();
        internal void Save() {
            if (Sent.Count>300) Sent=Sent.Skip(Sent.Count-200).ToList();
            Storage.Write(Path.Combine(Storage.Dir,"settings.json"),new JavaScriptSerializer().Serialize(this));
        }
        internal bool Once(string key) {
            if (Sent.Contains(key)) return false;
            Sent.Add(key); Save(); return true;
        }
    }
    internal sealed class Reminders
    {
        readonly Preferences config;
        readonly Action<string,string> send;
        internal Reminders(Preferences config, Action<string,string> send) { this.config=config; this.send=send; }
        internal static string TimeLeft(TimeSpan time)
        {
            if(time.TotalSeconds<=0) return "00:00:00";
            time=TimeSpan.FromSeconds(Math.Ceiling(time.TotalSeconds));
            return (time.Days>0 ? time.Days+"天 " : "") + time.ToString(@"hh\:mm\:ss",CultureInfo.InvariantCulture);
        }
        internal void Compare(List<Report> before,List<Report> after,DateTimeOffset now)
        {
            if(!config.PublicAlerts) return;
            foreach(var r in after) {
                var old=before.FirstOrDefault(x=>x.Marker==r.Marker || x.Id==r.Id);
                if (old!=null && r.Signature==old.Signature) continue;
                bool isNew=old==null;
                if(r.Confirmed.HasValue && now-r.Confirmed.Value<TimeSpan.FromHours(6)) {
                    if(config.Once("confirmed:"+r.Type+r.Url)) send("Codex · "+r.Category+"有发放消息","公开消息发布于 "+Report.Local(r.Confirmed.Value)+"。请在 Codex 中查看个人到账情况。");
                } else if(r.Active(now) && (now-r.Published<TimeSpan.FromHours(48) || r.End.HasValue)) {
                    if (config.Once("news:"+r.Marker+r.Signature)) send("Codex · "+r.Category+(isNew?"新预告":"预告已更新"), r.Detail(now)+"。点击查看原帖和适用范围。");
                }
            }
        }
        internal void Check(Allowance[] limits, IEnumerable<Report> news, DateTimeOffset now)
        {
            if(config.PersonalAlerts) foreach(var a in limits) {
                if(!a.Reset.HasValue || a.Observed>=a.Reset.Value) continue;
                var reset=a.Reset.Value;
                string key="limit:"+a.Minutes+":"+reset.UtcTicks;
                var left=reset-now;
                var label=a.Minutes==300?"5 小时额度":"每周额度";
                if(left.TotalSeconds>0 && left.TotalMinutes<=config.Lead && config.Once("early:"+key))
                    send("Codex · "+label+"即将重置","本机记录的重置时间为 "+Report.Local(reset)+"，还剩 "+TimeLeft(left)+"。");
                if(left.TotalSeconds<=0 && left.TotalMinutes>=-3 && config.Once("due:"+key))
                    send("Codex · "+label+"已到重置时间","已到本机记录的 "+Report.Local(reset)+"，请查看 Codex 最新额度。");
            }
            if(config.PublicAlerts) foreach(var r in news) {
                if(r.State!="pending") continue;
                if(r.Start.HasValue) Boundary(r,r.Start.Value,now,"预告日开始（估算）");
                if(r.End.HasValue) Boundary(r,r.End.Value,now,r.Kind=="day"?"预告日结束（估算）":r.Kind=="by"?"预告截止时间":"预告时间");
            }
        }
        void Boundary(Report r, DateTimeOffset date,DateTimeOffset now,string label)
        {
            string key=r.Marker+":"+date.UtcTicks;
            var left=date-now;
            if(left.TotalSeconds>0 && left.TotalMinutes<=config.Lead && config.Once("near:"+key))
                send("Codex · "+r.Category+"提醒",label+" "+Report.Local(date)+"，还剩 "+TimeLeft(left)+"。以实际发放为准。");
            if(left.TotalSeconds<=0 && left.TotalMinutes>=-3 && config.Once("past:"+key))
                send("Codex · "+r.Category+"提醒","已到"+label+"，请以最新公告和个人额度为准。");
        }
    }
}
