using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms=System.Windows.Forms;
using Icon=System.Drawing.Icon;
[assembly:AssemblyTitle("Codex 重置提醒")]
[assembly:AssemblyDescription("Windows 托盘 · 公开预告与本机额度倒计时")]
[assembly:AssemblyVersion("1.0.1.0")]

namespace ResetWatch
{
    internal class App
    {
        const string RunPath=@"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName="CodexResetReminder";
        const string WakeName=@"Local\CodexResetReminder.Wake.1";
        static readonly string StartupValue="\""+Assembly.GetExecutingAssembly().Location+"\" --tray";
        static readonly string HelpUrl="https://help.openai.com/en/articles/20001498-how-resets-work-in-codex";
        Window win;
        Preferences settings;
        Reminders reminders;
        Forms.NotifyIcon tray;
        Icon icon;
        DispatcherTimer timer;
        bool closing, syncing, reading, loaded, initialized;
        int page;
        Feed org=new Feed(),net=new Feed();
        DateTimeOffset nextNews, nextQuota, lastTick, nextTray, lastManual;
        Allowance[] limits=new Allowance[0];
        List<Report> reports=new List<Report>();
        string logState="";
        Dictionary<Report,TextBlock> logTimers=new Dictionary<Report,TextBlock>();
        RegisteredWaitHandle wake;
        T UI<T>(string name) where T:class { return (T)win.FindName(name); }
        TextBlock Text(string name) { return UI<TextBlock>(name); }
        static Brush BrushOf(string color) { var b=(Brush)new BrushConverter().ConvertFromString(color); b.Freeze(); return b; }
        void ShowUI(string name,bool yes) { UI<FrameworkElement>(name).Visibility=yes?Visibility.Visible:Visibility.Collapsed; }
        void Bind(string name,Action act) { UI<Button>(name).Click+=delegate{act();}; }
        static void Open(string url)
        {
            if (url!=HelpUrl && url!="https://nextreset.org/" && url!="https://nextreset.net/" && News.SafeLink(url)!=url) return;
            try { Process.Start(new ProcessStartInfo(url){UseShellExecute=true}); }
            catch(Exception){MessageBox.Show("无法打开浏览器。可复制以下网址查看。\n"+url,"Codex 重置提醒");}
        }
        [STAThread]
        static int Main(string[] args)
        {
            bool render=args.Length==2 && args[0]=="--render";
            try {
                ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
                ServicePointManager.Expect100Continue=false;
                var wpf=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
                if(render) {
                    Storage.Dir=Path.GetFullPath(args[1]);
                    var run=new App(); run.Setup(); run.Render(); return 0;
                }
                bool created;
                using(var evt=new EventWaitHandle(false,EventResetMode.AutoReset,WakeName,out created)) {
                    if(!created) { evt.Set();return 0; }
                    var app=new App();
                    app.Setup();
                    app.Start(evt,args.Contains("--tray"));
                    wpf.SessionEnding+=delegate { app.closing=true; app.Dispose(); };
                    wpf.Exit+=delegate{app.Dispose();};
                    return wpf.Run();
                }
            } catch(Exception ex) {
                if(render) File.WriteAllText(Path.Combine(Storage.Dir,"render-error.txt"),ex.ToString());
                else MessageBox.Show("提醒工具未能运行。\n"+ex.GetBaseException().Message,"Codex 重置提醒");
                return 1;
            }
        }
        void Setup()
        {
            var asm=Assembly.GetExecutingAssembly();
            using(var stream=asm.GetManifestResourceStream("Panel.xaml")) win=(Window)XamlReader.Load(stream);
            var scale=Math.Min(1.0,Math.Min(SystemParameters.WorkArea.Height/568.0,SystemParameters.WorkArea.Width/450.0));
            win.Width=450*scale; win.Height=568*scale;
            using(var image=asm.GetManifestResourceStream("watch.ico"))
                win.Icon=BitmapFrame.Create(image,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);
            settings=Storage.Load();
            reminders=new Reminders(settings,Notify);
            win.Topmost=settings.Pin;
            UI<CheckBox>("PublicAlerts").IsChecked=settings.PublicAlerts;
            UI<CheckBox>("PersonalAlerts").IsChecked=settings.PersonalAlerts;
            UI<CheckBox>("Pin").IsChecked=settings.Pin;
            UI<CheckBox>("Auto").IsChecked=AutoStart();
            UI<ComboBox>("Lead").SelectedIndex=Array.IndexOf(Preferences.Choices,settings.Lead);
            UI<ComboBox>("Lead").SelectionChanged+=delegate{
                int index=UI<ComboBox>("Lead").SelectedIndex;
                if(index>=0) {settings.Lead=Preferences.Choices[index];settings.Save();}
            };
            foreach(var name in new[]{"PublicAlerts","PersonalAlerts","Pin"}) UI<CheckBox>(name).Click+=delegate{
                settings.PublicAlerts=UI<CheckBox>("PublicAlerts").IsChecked==true;
                settings.PersonalAlerts=UI<CheckBox>("PersonalAlerts").IsChecked==true;
                win.Topmost=settings.Pin=UI<CheckBox>("Pin").IsChecked==true;
                settings.Save();
            };
            UI<CheckBox>("Auto").Click+=delegate{
                var chk=UI<CheckBox>("Auto");
                try {
                    using(var k=Registry.CurrentUser.CreateSubKey(RunPath)){
                        if(chk.IsChecked==true) k.SetValue(RunName,StartupValue);
                        else if(AutoStart()) k.DeleteValue(RunName,false);
                    }
                } catch(Exception){ MessageBox.Show(win,"未能修改登录启动项。","Codex 重置提醒"); }
                chk.IsChecked=AutoStart();
            };
            Bind("Prefs",()=>Switch(page==2?0:2)); Bind("Back",()=>Switch(0)); Bind("History",()=>Switch(1));
            Bind("Org",()=>Open("https://nextreset.org/")); Bind("Net",()=>Open("https://nextreset.net/")); Bind("Help",()=>Open(HelpUrl));
            Bind("Refresh",Manual);
            Bind("HideWin",Hide); Bind("Tray",Hide); Bind("Exit",Quit);
            Bind("Test",()=>Notify("Codex · 测试通知","提醒工具正在运行。收起到托盘后仍会检查预告和额度。"));
            UI<Grid>("Header").MouseLeftButtonDown+=(sender,e)=>{ if (e.LeftButton==MouseButtonState.Pressed) {try {win.DragMove();} catch(InvalidOperationException) {}} };
            win.Closing+=(sender,e)=>{if(!closing){e.Cancel=true;Hide();}};
            win.KeyDown+=(sender,e)=>{if(e.Key==Key.Escape){if(page==0) Hide(); else Switch(0);} if(e.Key==Key.F5) Manual();};
        }
        bool AutoStart()
        {
            try {return String.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\"+RunPath,RunName,"") as string,StartupValue,StringComparison.OrdinalIgnoreCase);} catch(Exception){return false;}
        }
        void Start(EventWaitHandle evt,bool silent)
        {
            icon=new Icon(Assembly.GetExecutingAssembly().GetManifestResourceStream("watch.ico"),32,32);
            var menu=new Forms.ContextMenuStrip();
            menu.Items.Add("打开重置提醒",null,delegate{Reveal(0);});
            menu.Items.Add("重置动态",null,delegate{Reveal(1);});
            menu.Items.Add("提醒设置",null,delegate{Reveal(2);});
            menu.Items.Add("立即刷新",null,delegate{Manual();});
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出",null,delegate{Quit();});
            tray=new Forms.NotifyIcon { Icon=icon, Text="Codex 重置提醒", ContextMenuStrip=menu, Visible=true };
            tray.MouseClick+=(o,e)=>{if(e.Button==Forms.MouseButtons.Left) {if(win.IsVisible && win.IsActive) Hide(); else Reveal(0);}};
            tray.BalloonTipClicked+=delegate {Reveal(0);};
            wake=ThreadPool.RegisterWaitForSingleObject(evt,(o,t)=>win.Dispatcher.BeginInvoke((Action)(()=>Reveal(0))),null,Timeout.Infinite,false);
            timer=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1)};
            timer.Tick+=delegate{Tick();};timer.Start();
            if(!silent) Reveal(0);
            win.Dispatcher.BeginInvoke((Action)Tick);
        }
        void Dispose()
        {
            if(timer!=null)timer.Stop();
            if(wake!=null){wake.Unregister(null);wake=null;}
            if(tray!=null){tray.Visible=false;tray.Dispose();tray=null;}
            if(icon!=null){icon.Dispose();icon=null;}
        }
        void Quit(){closing=true;Application.Current.Shutdown();}
        void Hide(){win.Hide();}
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr handle);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr handle,int command);
        void Reveal(int tab)
        {
            var bounds=SystemParameters.WorkArea;
            if(!win.IsVisible) {
                win.Left=Math.Max(bounds.Left,bounds.Right-win.Width);
                win.Top=Math.Max(bounds.Top,bounds.Bottom-win.Height);
            }
            Switch(tab);
            if(win.WindowState==WindowState.Minimized) win.WindowState=WindowState.Normal;
            win.Show();
            // On a hidden login launch, Windows can apply SW_HIDE to the first native ShowWindow call.
            var handle=new WindowInteropHelper(win).Handle;
            if(handle!=IntPtr.Zero && !IsWindowVisible(handle)) ShowWindow(handle,5);
            win.Activate();
            if(!settings.Pin){win.Topmost=true;win.Topmost=false;}
        }
        void Switch(int tab)
        {
            page=tab;
            ShowUI("Home",tab==0);ShowUI("LogPage",tab==1);ShowUI("Options",tab==2);
            ShowUI("Back",tab!=0);ShowUI("Logo",tab==0);
            Text("TitleText").Text=tab==0?"Codex 重置提醒":tab==1?"重置动态":"提醒设置";
            if(tab==1){logState="";UI<ScrollViewer>("LogScroll").ScrollToTop();}
            Paint(DateTimeOffset.UtcNow);
        }
        void Notify(string title,string message)
        {
            if(tray!=null && !closing) tray.ShowBalloonTip(9000,title,message,Forms.ToolTipIcon.Info);
        }
        void Manual()
        {
            var now=DateTimeOffset.UtcNow;
            if(syncing || (now-lastManual).TotalSeconds<5) return;
            lastManual=now;nextQuota=nextNews=now;Tick();
        }
        void Tick()
        {
            var now=DateTimeOffset.UtcNow;
            var gap=now-lastTick;
            if(gap.TotalSeconds>90 || gap.TotalSeconds< -5){nextQuota=nextNews=nextTray=now;}
            lastTick=now;
            if(now>=nextQuota && !reading) ReadLimits();
            if(now>=nextNews && !syncing) ReadFeeds();
            if(!reading) reminders.Check(limits,Enumerable.Empty<Report>(),now);
            if(!syncing && loaded) reminders.Check(new Allowance[0],reports.Where(x=>Fresh(x)),now);
            if(win.IsVisible) Paint(now);
            if(now>=nextTray) { Tooltip(now);nextTray=now.AddSeconds(15); }
        }
        bool Fresh(Report r){return (r.Source=="NextReset.org"?org:net).Good;}
        async void ReadLimits()
        {
            reading=true;
            try { limits=await Task.Run(()=>Quota.Read()); }
            catch(Exception) { limits=new Allowance[0]; }
            finally { reading=false;nextQuota=DateTimeOffset.UtcNow.AddSeconds(30); nextTray=DateTimeOffset.MinValue; }
        }
        async void ReadFeeds()
        {
            syncing=true;
            try {
                var feeds=await Task.WhenAll(Task.Run(()=>News.Read(Storage.Dir,true,true)),Task.Run(()=>News.Read(Storage.Dir,false,true)));
                var now=DateTimeOffset.UtcNow;
                org=feeds[0];net=feeds[1];
                var updated=News.Combine(org,net,now);
                if(initialized) reminders.Compare(reports,updated.Where(r=>Fresh(r)).ToList(),now);
                reports=updated;
                if(org.Good || net.Good) initialized=true;
                logState="";
            }
            finally {
                loaded=true;syncing=false;nextNews=DateTimeOffset.UtcNow.AddMinutes(2);nextTray=DateTimeOffset.MinValue;
            }
        }
        void Tooltip(DateTimeOffset now)
        {
            string label="Codex · "+(reports.Any(r=>r.Active(now))?"有重置预告":!org.Good && !net.Good?"等待更新":"暂无新预告");
            foreach(var item in limits.Where(q=>q.Reset>now))
                label+="\n"+(item.Minutes==300?"5小时":"本周")+" "+(100-item.Used).ToString("0.#")+"% · "+Report.Local(item.Reset.Value);
            tray.Text=label.Substring(0,Math.Min(63,label.Length));
        }

        void Paint(DateTimeOffset now)
        {
            UI<Button>("Refresh").IsEnabled=!syncing && (now-lastManual).TotalSeconds>=5;
            var status=Text("Sync");
            bool any=org.Good||net.Good,both=org.Good&&net.Good;
            var check=net.Good?net.Checked:org.Checked;
            var syncTime=check.LocalDateTime.ToString("HH:mm");
            status.Text=Storage.Error?"无法保存本机设置或缓存":syncing||!loaded?"正在检查公开预告…":
                !any?(reports.Count>0?"检查失败 · 显示上次记录":"预告暂不可用 · 稍后自动重试"):
                both?"NextReset  ·  "+syncTime+" 已检查":"部分来源不可用  ·  "+syncTime+" 已检查";
            status.ToolTip="NextReset.net  "+Health(net)+"\nNextReset.org  "+Health(org)+"\n时间均按本机时区显示";
            UI<System.Windows.Shapes.Ellipse>("StatusDot").Fill=BrushOf(syncing?"#968DE5":both&&!Storage.Error?"#16A68B":"#DD8C34");
            if(page==1) {Log(now);return;}
            if(page==2) return;
            var pending=reports.Where(x=>x.Active(now)).OrderBy(x=>x.Target(now)??DateTimeOffset.MaxValue).ToList();
            var live=pending.FirstOrDefault();
            var recent=reports.FirstOrDefault(x=>x.Confirmed.HasValue && x.Type=="automatic_global");
            var hint=Text("Hint");
            UI<System.Windows.Shapes.Ellipse>("Beacon").Fill=BrushOf(live!=null?"#FFBE70":any?"#73E9CC":"#C9C4FA");
            if(live==null) {
                Text("HeroLabel").Text="临时重置预告";UI<Button>("History").ToolTip="查看全部公告和原帖";
                Text("Hero").Text=!loaded?"正在检查预告":any?"暂无新预告":"暂时无法确认";
                hint.Text=!loaded?"正在获取公开消息":!any?"将自动重试，个人倒计时仍可用":settings.PublicAlerts?"有新预告时将通过 Windows 通知你":"已关闭预告通知，可在设置中开启";
                hint.ToolTip=null;
            } else {
                var t=live.Target(now);
                Text("HeroLabel").Text=(Fresh(live)?"":"缓存 · ")+live.Category+" · "+live.Label(now);
                UI<Button>("History").ToolTip=pending.Count+" 条预告，点击查看全部倒计时";
                if(pending.Count>1) Text("HeroLabel").Text+="  (+"+(pending.Count-1)+")";
                Text("Hero").Text=t.HasValue?Reminders.TimeLeft(t.Value-now):live.Rolling?"等待发放确认":"已有预告，时间待定";
                hint.Text=t.HasValue?live.Detail(now):"已发布 "+Reminders.TimeLeft(now-live.Published)+" · 查看动态";
                hint.ToolTip=live.Text;
            }
            var last=Text("Recent");
            last.Text=recent==null?"暂无已确认的公开记录":"上次公开重置  "+Report.Local(recent.Confirmed.Value)+"  ·  已过 "+Short(now-recent.Confirmed.Value);
            last.ToolTip=recent==null?null:"公开发放消息时间，不代表个人额度到账时间";
            var obs=Text("Observed");
            obs.Text=limits.Length==0?(reading?"读取本机记录中":"暂无记录，请先使用 Codex"):
                "本机记录  "+(limits[0].Observed.LocalDateTime.Date==now.LocalDateTime.Date?limits[0].Observed.LocalDateTime.ToString("HH:mm"):Report.Local(limits[0].Observed));
            WindowRow("Five",300,now);WindowRow("Week",10080,now);
        }
        static string Health(Feed f)
        {
            if(f.Checked==default(DateTimeOffset)) return "尚未取得数据";
            return (f.Failed?"检查失败，缓存 ":f.Stale?"源数据较旧 ":"已检查 ")+Report.Local(f.Checked)+(f.AsOf==DateTimeOffset.MinValue?"":"  ·  数据 "+Report.Local(f.AsOf));
        }
        static string Short(TimeSpan age)
        {
            if(age.TotalDays>=1) return age.Days+"天"+age.Hours+"时";
            if(age.TotalHours>=1) return age.Hours+"时"+age.Minutes+"分";
            return Math.Max(0,age.Minutes)+"分钟";
        }
        void WindowRow(string key,int minutes,DateTimeOffset now)
        {
            var item=limits.FirstOrDefault(x=>x.Minutes==minutes);
            bool old=item!=null && item.Reset<=now;
            var pct=Text(key+"Pct");var date=Text(key+"Date");var clock=Text(key+"Clock");
            var bar=UI<Border>(key+"Fill");
            double remaining=item==null||old?0:100-item.Used;
            pct.Text=item==null||old?"—":remaining.ToString("0.#")+"%";
            bar.Width=352*remaining/100;
            if(item==null) {date.Text=reading?"正在读取":"未获取到此额度";clock.Text="";return;}
            if(old){date.Text=Report.Local(item.Reset.Value)+" 已到期";clock.Text="等待新记录";return;}
            if(!item.Reset.HasValue){ date.Text="未提供重置时间";clock.Text="";return;}
            var value=item.Reset.Value.LocalDateTime;
            var day=value.Date==now.LocalDateTime.Date?"今天":value.Date==now.LocalDateTime.Date.AddDays(1)?"明天":value.ToString("M 月 d 日");
            date.Text=day+" "+value.ToString("HH:mm")+" 重置";
            date.ToolTip=value.ToString("yyyy-MM-dd HH:mm:ss")+"  ·  本机时区";
            clock.Text=Reminders.TimeLeft(item.Reset.Value-now);
        }

        static string LogTime(Report r,DateTimeOffset now)
        {
            var target=r.Target(now);
            return target.HasValue ? "还剩  "+Reminders.TimeLeft(target.Value-now) : "已发布  "+Reminders.TimeLeft(now-r.Published);
        }
        void Log(DateTimeOffset now)
        {
            string code=string.Join(",",reports.Select(r=>r.Marker+r.Label(now)));
            if(logState=="ok"+code) {
                foreach (var pair in logTimers) pair.Value.Text=LogTime(pair.Key,now);
                return;
            }
            logTimers.Clear(); logState="ok"+code;
            var panel=UI<StackPanel>("LogItems");panel.Children.Clear();
            if(reports.Count==0)panel.Children.Add(new TextBlock{Text="暂无可查看的动态",Margin=new Thickness(4,18,0,0)});
            foreach(var row in reports) {
                var r=row;
                var sp=new StackPanel();
                var title=new DockPanel();
                var link=new Button {Content="原帖 ↗",FontSize=12,Foreground=BrushOf("#5647CA"),Padding=new Thickness(6,4,2,4)};
                link.Click+=delegate{Open(r.Url);};
                DockPanel.SetDock(link,Dock.Right);title.Children.Add(link);
                title.Children.Add(new TextBlock {Text=r.Category+" · "+r.Label(now), FontSize=14, FontWeight=FontWeights.DemiBold,
                    Foreground=BrushOf(r.Active(now)?"#B86611":r.Confirmed.HasValue?"#0C836E":"#51596F"), VerticalAlignment=VerticalAlignment.Center});
                sp.Children.Add(title);
                if(r.Active(now)) {
                    var counter=new TextBlock {Text=LogTime(r,now),FontSize=16,Foreground=BrushOf("#604BC8"),Margin=new Thickness(0,4,0,2), FontWeight=FontWeights.DemiBold};
                    logTimers[r]=counter; sp.Children.Add(counter);
                }
                sp.Children.Add(new TextBlock{Text=r.Detail(now), Margin=new Thickness(0,4,0,3),Foreground=BrushOf("#414963")});
                if(!r.Confirmed.HasValue && !String.IsNullOrEmpty(r.Text)) sp.Children.Add(new TextBlock {Text=r.Text,TextWrapping=TextWrapping.Wrap,MaxHeight=80,TextTrimming=TextTrimming.CharacterEllipsis,Foreground=BrushOf("#636980"),FontSize=12,ToolTip=r.Text});
                if(!String.IsNullOrWhiteSpace(r.Plans) && r.Plans!="unspecified" && r.Plans!="broad") sp.Children.Add(new TextBlock{Text="适用范围  "+r.Plans,FontSize=12,Foreground=BrushOf("#687087"),TextWrapping=TextWrapping.Wrap});
                string source=r.Source+(string.IsNullOrEmpty(r.Revision)?"":"  ·  修订 "+r.Revision)+"  ·  "+r.Published.LocalDateTime.ToString("yyyy/MM/dd HH:mm");
                var metadata=new TextBlock{Text=source,FontSize=11.5,Foreground=BrushOf("#747A90"),Margin=new Thickness(0,5,0,0),ToolTip=r.Id};
                sp.Children.Add(metadata);
                if(r.Original!=null && r.Original!=r.Url) {
                    var original=new Button{Content="查看最初预告 ↗",HorizontalAlignment=HorizontalAlignment.Left,Padding=new Thickness(0,5,0,0),Foreground=BrushOf("#5647CA"),FontSize=12};
                    original.Click+=delegate{Open(r.Original);}; sp.Children.Add(original);
                }
                panel.Children.Add(new Border{Child=sp,CornerRadius=new CornerRadius(13),Background=Brushes.White,Padding=new Thickness(13,10,13,13),Margin=new Thickness(0,0,5,9)});
            }
        }

        void Render()
        {
            var now=DateTimeOffset.UtcNow;
            org=News.Read(Storage.Dir,true,false);net=News.Read(Storage.Dir,false,false);loaded=true;
            reports=News.Combine(org,net,now);limits=Quota.Read();
            var summary=String.Format("reports={0} active={1} limits={2}",reports.Count,reports.Count(r=>r.Active(now)),String.Join(" | ",limits.Select(a=>a.Minutes+" min "+(100-a.Used)+"% "+a.Reset)));
            File.WriteAllText(Path.Combine(Storage.Dir,"summary.txt"),summary);
            Switch(0);Snapshot("home");Switch(1);Snapshot("history");Switch(2);Snapshot("settings");
            reports.Insert(0,new Report{Id="testing",State="pending",Start=now.AddHours(8),End=now.AddHours(32),Published=now.AddHours(-2),Kind="day",Source="NextReset.org"});
            Switch(0);Snapshot("estimate");
        }
        void Snapshot(string name)
        {
            var root=(FrameworkElement)win.Content;
            root.Measure(new Size(450,568));root.Arrange(new Rect(0,0,450,568));root.UpdateLayout();
            var render=new RenderTargetBitmap(675,852,144,144,PixelFormats.Pbgra32);render.Render(root);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(render));
            using(var output=File.Create(Path.Combine(Storage.Dir,name+".png"))) png.Save(output);
        }
    }
}
