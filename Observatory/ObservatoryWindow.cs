using OpenAIWorkTank.Services;
using OpenAIWorkTank.App;
using System.Runtime.InteropServices;

namespace OpenAIWorkTank.Observatory;

public sealed class ObservatoryWindow : Form
{
    private const uint WmSetRedraw = 0x000B;

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    private static readonly string[] Pages = ["Áttekintés","Előzmények","Modellek","Projektek","Beszélgetések","Gépek","Ajándékok","Beállítások"];
    private static readonly string[] Glyphs = ["◉","▥","◈","▰","▤","▣","◇","⚙"];
    private readonly ObservatoryService service;
    private sealed class BufferedFlow : FlowLayoutPanel
    {
        public BufferedFlow() { DoubleBuffered = true; }
    }

    private readonly FlowLayoutPanel page = new BufferedFlow() { Dock=DockStyle.Fill, AutoScroll=true, WrapContents=false,
        FlowDirection=FlowDirection.TopDown, BackColor=Palette.Bg, Padding=new Padding(24,19,24,8) };
    private readonly Dictionary<string,Button> navigation = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval=30_000 };
    private DashboardData? data;
    private string selected="Áttekintés";
    private string? renderedPage;
    private bool weekly=true, plannedForecast=true;
    private int? weeklyReserve, fiveReserve;
    private double? scenarioRate;
    private bool refreshing;
    private Label? statusLabel;
    private readonly Label nodeState = Label("",10,Palette.Muted);

    public ObservatoryWindow(ObservatoryService service)
    {
        this.service=service;
        Text=$"Codex Observatory v{ReleaseInfo.Version}";
        AutoScaleMode=AutoScaleMode.Dpi;
        BackColor=Palette.Bg;
        ForeColor=Palette.Text;
        Font=new Font("Segoe UI",10);
        DoubleBuffered=true;
        Size=new Size(1240,840);
        MinimumSize=new Size(850,620);
        StartPosition=FormStartPosition.CenterScreen;
        var side=new Panel { Dock=DockStyle.Left, Width=196, Padding=new Padding(16,22,16,12), BackColor=Palette.Bg };
        side.Paint+=(_,e)=>Charts.Line(e.Graphics,Palette.Line,1,side.Width-1,0,side.Width-1,side.Height);
        var items=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,WrapContents=false,FlowDirection=FlowDirection.TopDown };
        var brand=new Panel { Width=160, Height=55, Margin=new Padding(0,0,0,16) };
        brand.Paint+=(_,e)=>
        {
            var g=e.Graphics;g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen=new Pen(Color.FromArgb(150,Palette.Teal),1);
            g.DrawEllipse(pen,1,8,34,34);g.DrawEllipse(pen,7,14,22,22);g.DrawEllipse(pen,12,19,12,12);
            Charts.Line(g,Palette.Teal,1.5f,18,25,29,13);
            Charts.Text(g,"OBSERVATORY",Palette.Text,42,7,11,true);
            Charts.Text(g,"COMMUNITY EDITION",Palette.Muted,42,28,8);
        };
        items.Controls.Add(brand);
        items.Controls.Add(Label("MŰSZERFAL",9,Palette.Muted,true));
        for(var i=0;i<Pages.Length;i++)
        {
            var name=Pages[i];
            var button=Button($"{Glyphs[i]}    {name}",()=>OpenPage(name));
            button.Width=158;button.Height=40;button.TextAlign=ContentAlignment.MiddleLeft;
            navigation[name]=button;items.Controls.Add(button);
        }
        var footer=new FlowLayoutPanel {Dock=DockStyle.Bottom,Height=120,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        footer.Controls.Add(Label("ESZKÖZÖK",8,Palette.Muted,true));
        footer.Controls.Add(Label("● Helyi megfigyelés",10,Palette.Teal));
        footer.Controls.Add(nodeState);
        side.Controls.Add(items);side.Controls.Add(footer);
        Controls.Add(page);Controls.Add(side);
        page.SizeChanged+=(_,_)=>SizeRows();
        timer.Tick+=async (_,_)=> { if(Visible && selected=="Áttekintés" && ActiveControl is not UpDownBase) await LoadData(); };
        Shown+=async (_,_)=>{timer.Start();await LoadData();};
        Disposed+=(_,_)=>timer.Dispose();
        FormClosing+=(_,e)=>{if(e.CloseReason==CloseReason.UserClosing){e.Cancel=true;Hide();}};
    }

    public void OpenPage(string name)
    {
        selected=Pages.Contains(name)?name:Pages[0];
        foreach(var b in navigation){b.Value.BackColor=b.Key==selected?Color.FromArgb(32,54,50):Palette.Bg;b.Value.ForeColor=b.Key==selected?Palette.Teal:Palette.Muted;}
        _ = LoadData();
    }

    internal void RenderFixture(DashboardData fixture, string name)
    {
        data = fixture;
        selected = name;
        Render();
    }

    private async Task LoadData()
    {
        if(refreshing || IsDisposed)return;
        refreshing=true;
        try
        {
            var updated=await Task.Run(service.Read);
            if (selected == renderedPage && selected == "Áttekintés" && data is { } old &&
                updated.Settings == old.Settings && updated.Quota.Length == old.Quota.Length &&
                updated.Current?.EventId == old.Current?.EventId && updated.Local.Length == old.Local.Length &&
                updated.Local.LastOrDefault()?.EventId == old.Local.LastOrDefault()?.EventId &&
                updated.Gifts.SequenceEqual(old.Gifts) && updated.Native.Select(x=>x.SnapshotId).SequenceEqual(old.Native.Select(x=>x.SnapshotId)) &&
                (updated.Titles?.Count ?? 0) == (old.Titles?.Count ?? 0) &&
                (updated.Titles is null || updated.Titles.All(pair => old.Titles?.GetValueOrDefault(pair.Key) == pair.Value)) &&
                updated.Diagnostics.FirstOrDefault(x=>x.Provider=="Dots Bridge")?.Status == old.Diagnostics.FirstOrDefault(x=>x.Provider=="Dots Bridge")?.Status)
            {
                data=updated;
                if (!IsDisposed && statusLabel is not null) statusLabel.Text=Freshness(updated);
                return;
            }
            data=updated;
            if(!IsDisposed)Render();
        }
        catch(Exception error) when (error is IOException or ObjectDisposedException or System.Text.Json.JsonException)
        { if(!IsDisposed && statusLabel is not null)statusLabel.Text="A helyi adatbázis most nem elérhető."; }
        finally{refreshing=false;}
    }

    private void Render()
    {
        if(data is not { } d)return;
        var offset=renderedPage==selected ? -page.AutoScrollPosition.Y : 0;
        renderedPage=selected;
        // Keep the old frame on screen while the new view lays out its native controls.
        var redrawHandle = page.IsHandleCreated && page.Visible ? page.Handle : 0;
        if (redrawHandle != 0) SendMessage(redrawHandle, WmSetRedraw, 0, 0);
        page.SuspendLayout();
        try
        {
            while(page.Controls.Count>0)page.Controls[0].Dispose();
            nodeState.Text=d.Diagnostics.FirstOrDefault(x=>x.Provider=="Dots Bridge")?.Status ?? "Helyi adatbázis";
            var heading=Card(68,false);
            Flow(heading,Label("CODEX / ERŐFORRÁS-ANALITIKA",9,Palette.Muted,true),
                Label(selected=="Áttekintés"?"Kvóta áttekintése":selected,25,Palette.Text,true));
            statusLabel=Label(Freshness(d),9,Palette.Muted);
            statusLabel.Dock=DockStyle.Right;statusLabel.TextAlign=ContentAlignment.MiddleRight;
            heading.Controls.Add(statusLabel);
            statusLabel.BringToFront();
            Add(heading);
            switch(selected)
            {
                case "Áttekintés": Overview(d);break;
                case "Előzmények": History(d);break;
                case "Modellek": Models(d);break;
                case "Projektek": Projects(d);break;
                case "Beszélgetések": Conversations(d);break;
                case "Gépek": Nodes(d);break;
                case "Ajándékok": Gifts(d);break;
                case "Beállítások": Settings(d);break;
            }
            Add(Label($"OBSERVATORY / {ReleaseInfo.Version}   ·   Helyi idő   ·   "+Freshness(d),8,Palette.Muted));
            SizeRows();
        }
        finally
        {
            try
            {
                page.ResumeLayout();
                page.AutoScrollPosition = new Point(0, offset);
            }
            finally
            {
                if (redrawHandle != 0)
                {
                    SendMessage(redrawHandle, WmSetRedraw, 1, 0);
                    page.Invalidate(true);
                }
            }
        }
    }

    private static string Freshness(DashboardData d)
    {
        if(d.Current is not { } q)return "NINCS KVÓTAADAT";
        var fresh=q.Status=="fresh" && DateTimeOffset.UtcNow-q.Time<=TimeSpan.FromMinutes(3);
        return $"{(fresh?"FRISS":"TÁROLT")}  ·  {Wire.Local(q.Time):yyyy-MM-dd HH:mm}";
    }
    private void SizeRows()
    {
        var width=Math.Max(1,page.ClientSize.Width-page.Padding.Horizontal-SystemInformation.VerticalScrollBarWidth);
        foreach(Control control in page.Controls) control.Width=width;
    }
    private void Add(Control control)
    {
        control.Margin=new Padding(0,0,0,14);
        page.Controls.Add(control);
    }
    private static Panel Card(int height,bool bordered=true)
    {
        var panel=new Panel {Height=height,BackColor=bordered?Palette.Panel:Palette.Bg,Padding=bordered?new Padding(16,13,16,13):Padding.Empty};
        if(bordered)panel.Paint+=(_,e)=>
        {
            var bounds=new Rectangle(0,0,panel.Width-1,panel.Height-1);
            using var pen=new Pen(Palette.Line);
            if(bounds.Width>0 && bounds.Height>0)
            {
                e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var path=new System.Drawing.Drawing2D.GraphicsPath();
                path.AddRoundedRectangle(bounds, new Size(12,12));e.Graphics.DrawPath(pen,path);
            }
        };
        return panel;
    }
    private static Label Label(string value,float size,Color color,bool bold=false)=>new()
    {Text=value,AutoSize=true,ForeColor=color,Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular),Margin=new Padding(0,1,0,5)};
    private static Button Button(string value,Action clicked)
    {
        var b=new Button {Text=value,AutoSize=true,FlatStyle=FlatStyle.Flat,ForeColor=Palette.Text,BackColor=Color.FromArgb(34,52,64),Margin=new Padding(0,0,8,5),Padding=new Padding(6,1,6,1)};
        b.FlatAppearance.BorderColor=Palette.Line;b.Click+=(_,_)=>clicked();return b;
    }
    private static void Flow(Panel owner,params Control[] content)
    {
        var flow=new BufferedFlow {Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        flow.Controls.AddRange(content); owner.Controls.Add(flow);
    }
    private static void Stack(Panel panel,params Control[] content)
    {
        for(var i=content.Length-1;i>=0;i--){content[i].Dock=DockStyle.Top;panel.Controls.Add(content[i]);}
    }
    private static TableLayoutPanel Columns(int height,float[] shares,params Panel[] cards)
    {
        var grid=new TableLayoutPanel {RowCount=1,ColumnCount=shares.Length,Height=height,BackColor=Palette.Bg,Margin=Padding.Empty};
        grid.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        foreach(var share in shares)grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,share));
        for(var i=0;i<cards.Length;i++){cards[i].Dock=DockStyle.Fill;cards[i].Margin=new Padding(0,0,i==cards.Length-1?0:14,0);grid.Controls.Add(cards[i],i,0);}
        return grid;
    }
    private static Panel Section(string title,string subtitle,int height,Control view)
    {
        var panel=Card(height);
        view.Dock=DockStyle.Fill;
        var head=new Panel{Dock=DockStyle.Top,Height=51};
        Flow(head,Label(title,15,Palette.Text,true),Label(subtitle,9,Palette.Muted));
        panel.Controls.Add(view);panel.Controls.Add(head);
        return panel;
    }
    private int Reserve(DashboardData d) => weekly ? weeklyReserve ?? d.Settings.WeeklyReservePercent : fiveReserve ?? d.Settings.FiveHourReservePercent;

    private void Overview(DashboardData d)
    {
        var snap=d.Current;
        Add(Columns(147,[1,1,1],Kpi("HETI KVÓTA",snap?.WeeklyRemainingPercent,snap?.Reset(true),weeklyReserve??d.Settings.WeeklyReservePercent,Palette.Teal),
            Kpi("5 ÓRÁS KVÓTA",snap?.FiveHourRemainingPercent,snap?.Reset(false),fiveReserve??d.Settings.FiveHourReservePercent,Palette.Blue),
            GiftKpi(d)));
        var limit=Reserve(d);
        var now=snap?.Time??DateTimeOffset.UtcNow;
        var observed=Analytics.ObservedRate(d.Quota,weekly,now);
        var rate=scenarioRate is { } chosen?chosen/(weekly?24:1):observed.Rate;
        var defaultEvent=snap?.Reset(weekly);
        var plans=d.Plans.Where(x=>x.EventType=="GIFT_PLANNED" && x.AffectedWindow==(weekly?"weekly":"five_hour") && Wire.Utc(x.ScheduledAtUtc)>now).ToArray();
        var uniquePlan=plans.GroupBy(x=>x.PlanId).Where(x=>x.Count()==1).Select(x=>x.Single()).OrderBy(x=>x.ScheduledAtUtc).FirstOrDefault();
        var plan=plannedForecast && uniquePlan is not null && (defaultEvent is null || Wire.Utc(uniquePlan.ScheduledAtUtc)<defaultEvent)?uniquePlan:null;
        var target=plan is null?defaultEvent:Wire.Utc(plan.ScheduledAtUtc);
        var period=defaultEvent is { } end?$"{Wire.Local(end-(weekly?TimeSpan.FromDays(7):TimeSpan.FromHours(5))):MM.dd. HH:mm} → {Wire.Local(end):MM.dd. HH:mm}":"Ciklusidő nem ismert";
        var chart=Card(410);
        var buttons=new FlowLayoutPanel {Dock=DockStyle.Right,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,WrapContents=false,
            FlowDirection=FlowDirection.LeftToRight};
        var week=Button("Heti",()=>{weekly=true;scenarioRate=null;Render();});
        var shortWindow=Button("5 órás",()=>{weekly=false;scenarioRate=null;Render();});
        (weekly?week:shortWindow).BackColor=Color.FromArgb(35,67,63);
        buttons.Controls.AddRange([week,shortWindow]);
        var graphHead=new Panel{Dock=DockStyle.Top,Height=58};
        Flow(graphHead,Label("Megmaradt kvóta",15,Palette.Text,true),Label(period,9,Palette.Muted));
        graphHead.Controls.Add(buttons);buttons.BringToFront();
        var plot=new Plot(280,(g,r)=>Charts.Quota(g,r,d,weekly,limit,rate,plan)) {Dock=DockStyle.Fill};
        var legend=Label("━ Mért maradék     ┄ Ideális ütem / referencia     ┄ Alap-előrejelzés     ◇ Ajándék     ━ Tartalék",8,Palette.Muted);
        legend.Dock=DockStyle.Bottom;
        chart.Controls.Add(plot);chart.Controls.Add(legend);chart.Controls.Add(graphHead);
        var planner=Card(410);
        var hours=target is { } until?(until-now).TotalHours:0;
        var prediction=snap?.Remaining(weekly) is int remaining?Analytics.Predict(remaining,limit,hours,rate):null;
        var inp=Number(0,100,limit,0);
        inp.Validated+=(_,_)=>{if((int)inp.Value==limit)return;if(weekly)weeklyReserve=(int)inp.Value;else fiveReserve=(int)inp.Value;BeginInvoke(Render);};
        var burn=Number(0,240,(decimal)Math.Min(240,(scenarioRate??(observed.Rate??0)*(weekly?24:1))),1);
        var initialBurn=burn.Value;
        burn.Validated+=(_,_)=>{if(burn.Value==initialBurn)return;scenarioRate=(double)burn.Value;BeginInvoke(Render);};
        var check=new CheckBox{Text="Ajándék forgatókönyv (feltételes)",AutoSize=true,Checked=plannedForecast,ForeColor=Palette.Gold};
        check.CheckedChanged+=(_,_)=>{plannedForecast=check.Checked;Render();};
        var summary=Card(114);
        summary.Width=242;summary.BackColor=Color.FromArgb(20,33,42);
        Flow(summary,Label(plan is null?"NORMÁL RESET ELŐTT":"AJÁNDÉK HASZNÁLATA ELŐTT",8,Palette.Muted,true),
            Label(prediction?.Remaining is double predicted?Wire.Number(predicted)+"%":"—",25,
                prediction?.Margin<0?Palette.Red:plan is null?Palette.Teal:Palette.Gold,true),
            Label(prediction?.Margin is double margin?Wire.Number(margin)+" pp a tartalékhoz":"Nincs elegendő mérési adat.",8,Palette.Muted));
        Flow(planner,Label("Fogyasztástervező",15,Palette.Text,true),summary,
            Label("Biztonságosan elkölthető   "+Wire.Number(prediction?.Budget)+" pp",9,Palette.Muted),
            Label("Megengedett napi átlag   "+Wire.Number(prediction?.Daily)+" pp/nap",9,Palette.Muted),
            Label("Megengedett órai átlag   "+Wire.Number(prediction?.Hourly)+" pp/óra",9,Palette.Muted),
            Label("Tartalék / kimerülés  "+Wire.Number(prediction?.UntilReserve)+" / "+Wire.Number(prediction?.UntilEmpty)+" ó",9,Palette.Muted),
            Label("Tartalékhatár %",9,Palette.Red),inp,
            Label((weekly?"Várható pp/nap":"Várható pp/óra")+(scenarioRate.HasValue?" · szimulált":" · szerkeszthető"),9,Palette.Amber),burn,check,
            Label($"Lefedettség: {Wire.Number(observed.Coverage*100)}% · {observed.Samples} minta",8,Palette.Muted),
            Button("Mért ütem használata",()=>{scenarioRate=null;Render();}));
        Add(Columns(510,[2.55f,1],chart,planner));
        var today=Wire.Local(DateTimeOffset.UtcNow).Date;
        var midnight=new DateTimeOffset(today,TimeSpan.FromHours(3)).ToUniversalTime();
        var steps=Analytics.Differences(d.Quota,true,TimeSpan.FromMinutes(5));
        var hourly=Analytics.Bucket(steps,midnight,TimeSpan.FromHours(1),24);
        var plotBars=new Plot(168,(g,r)=>Charts.Bars(g,r,hourly,Enumerable.Range(0,24).Select(h=>h.ToString("00")).ToArray(),Palette.Teal));
        var mix=Mix(RecentModelEvents(d,7).Select(x=>(x.ModelId??"UNKNOWN",(double?)x.TotalTokens)));
        var modelPlot=new Plot(168,(g,r)=>Charts.Models(g,r,mix,"TOKEN"));
        Add(Columns(240,[1.12f,1],Section("Óránkénti fogyasztás",$"{today:yyyy-MM-dd} · heti keret · pp",240,plotBars),
            Section("Modellhasználat","7 helyi naptári nap · helyi Codex-tokenarány",240,modelPlot)));
        var projects=ProjectBars(d,d.Local.Where(x=>Wire.Utc(x.TimestampUtc)>=DateTimeOffset.UtcNow.AddDays(-7)));
        var bottom=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,ColumnCount=1};
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent,56));bottom.RowStyles.Add(new RowStyle(SizeType.Percent,44));
        bottom.Controls.Add(ChatGrid(d,true),0,0);
        var events=EventList(d);
        events.Dock=DockStyle.Fill;bottom.Controls.Add(events,0,1);
        Add(Columns(290,[1.12f,1],Section("Projektek és gépek","Utolsó 7 nap · helyi tokenesemények",290,projects),
            Section("Top beszélgetések","Teljes élettartam · natív vagy helyi",290,bottom)));
    }

    private Panel Kpi(string name,int? value,DateTimeOffset? reset,int reserve,Color color)
    {
        var card=Card(145);
        var track=new Plot(16,(g,r)=>
        {
            Charts.Fill(g,Palette.Line,new(1,5,r.Width-2,7));
            if(value.HasValue)Charts.Fill(g,color,new(1,5,(r.Width-2)*value.Value/100,7));
            var x=(r.Width-2)*reserve/100f+1;Charts.Line(g,Palette.Red,2,x,1,x,15);
        });
        Stack(card,Label(name+"   ·   Fiókszintű",10,Palette.Muted,true),
            Label(value is int v?$"{v}%":"—",29,color,true),track,
            Label(reset is { } dt?$"Reset: {Wire.Local(dt):MM-dd · HH:mm}   ·   {Countdown(dt)}":"Reset: nem ismert",9,Palette.Muted));
        return card;
    }
    private Panel GiftKpi(DashboardData d)
    {
        var panel=Card(145);
        var expiry=d.Current?.ManualResetCredits?.Select(x=>Wire.Utc(x.ExpiresAtUtc)).Where(x=>x is not null).Min();
        var next=d.Plans.Where(x=>x.EventType=="GIFT_PLANNED").OrderBy(x=>x.ScheduledAtUtc).FirstOrDefault();
        Flow(panel,Label("AJÁNDÉK RESET   ◇",10,Palette.Muted,true),
            Label(d.Current?.ManualResetsRemaining is long count?$"{count} elérhető":"—",27,Palette.Gold,true),
            Label(next is not null && Wire.Utc(next.ScheduledAtUtc) is { } planned?$"Tervezett használat: {Wire.Local(planned):MM-dd · HH:mm}":"Tervezett használat: nincs",9,Palette.Gold),
            Label(expiry is { } time?$"Lejár: {Wire.Local(time):MM-dd · HH:mm}":"Lejárat: nem ismert",9,Palette.Muted));
        return panel;
    }
    private static string Countdown(DateTimeOffset date)
    {
        var diff=date-DateTimeOffset.UtcNow;
        return diff<=TimeSpan.Zero?"elmúlt":diff.TotalDays>=1?$"{diff.Days} nap {diff.Hours} ó":$"{diff.Hours} ó {diff.Minutes} p";
    }
    private static NumericUpDown Number(decimal min,decimal max,decimal value,int decimals) =>new()
    {Minimum=min,Maximum=max,Value=Math.Clamp(value,min,max),DecimalPlaces=decimals,Increment=decimals==0?1m:.5m,
        Width=100,BackColor=Palette.Bg,ForeColor=Palette.Text,ThousandsSeparator=true};
    private static (string Name,double Value)[] Mix(IEnumerable<(string Name,double? Value)> rows) =>
        rows.Where(x=>x.Value is >0).GroupBy(x=>x.Name).Select(g=>(Name:g.Key,Value:g.Sum(x=>x.Value??0)))
            .OrderByDescending(x=>x.Value).ThenBy(x=>x.Name).ToArray();

    private static DataGridView Grid(string[] headers,IEnumerable<object?[]> rows)
    {
        var grid=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
            AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,RowHeadersVisible=false,BackgroundColor=Palette.Panel,
            BorderStyle=BorderStyle.None,GridColor=Palette.Line,EnableHeadersVisualStyles=false,MultiSelect=false,
            SelectionMode=DataGridViewSelectionMode.FullRowSelect,AllowUserToResizeRows=false};
        grid.ColumnHeadersDefaultCellStyle.BackColor=Palette.Panel;grid.ColumnHeadersDefaultCellStyle.ForeColor=Palette.Muted;
        grid.DefaultCellStyle.BackColor=Palette.Panel;grid.DefaultCellStyle.ForeColor=Palette.Text;
        grid.DefaultCellStyle.SelectionBackColor=Palette.Line;grid.DefaultCellStyle.SelectionForeColor=Palette.Text;
        grid.DefaultCellStyle.NullValue="—";
        foreach(var header in headers)grid.Columns.Add(header,header);
        foreach(var row in rows)grid.Rows.Add(row.Select(value=>value??"—").ToArray());
        return grid;
    }

    private void History(DashboardData d)
    {
        var now=DateTimeOffset.UtcNow;
        var panel=Card(110);
        var range=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=135};
        range.Items.AddRange(["5 óra","24 óra","7 nap","30 nap","90 nap","1 év","Összes","Egyéni"]);range.SelectedIndex=2;
        var resolution=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=120};
        resolution.Items.AddRange(["5 perc","15 perc","30 perc","1 óra","1 nap"]);resolution.SelectedIndex=3;
        var origin=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=155};origin.Items.AddRange(new object[]{"Összes",d.Settings.Node.NodeName}.Concat(d.Nodes.Select(x=>(object)x.NodeName).Distinct()).Append("Ismeretlen").ToArray());origin.SelectedIndex=0;
        var a=new DateTimePicker{Format=DateTimePickerFormat.Short,Value=Wire.Local(now.AddDays(-7)).DateTime,Width=130};
        var b=new DateTimePicker{Format=DateTimePickerFormat.Short,Value=Wire.Local(now).DateTime,Width=130};
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill};actions.Controls.AddRange([range,resolution,origin,a,b]);panel.Controls.Add(actions);
        Add(panel);
        var series=new List<Control>();
        void Update()
        {
            foreach(var item in series)item.Dispose();series.Clear();
            var durations=new[]{TimeSpan.FromHours(5),TimeSpan.FromDays(1),TimeSpan.FromDays(7),TimeSpan.FromDays(30),TimeSpan.FromDays(90),TimeSpan.FromDays(365)};
            var start=range.SelectedIndex<6?now-durations[range.SelectedIndex]:range.SelectedIndex==6?
                d.Quota.FirstOrDefault()?.Time??now.AddDays(-7):new DateTimeOffset(a.Value.Date,TimeSpan.FromHours(3)).ToUniversalTime();
            var end=range.SelectedIndex==7?new DateTimeOffset(b.Value.Date.AddDays(1),TimeSpan.FromHours(3)).ToUniversalTime():now;
            if(end<=start)return;
            foreach(var week in new[]{true,false})
            {
                var h=Section(week?"Heti előzmények":"5 órás előzmények","Globális fiókkvóta",330,
                    new Plot(252,(g,r)=>Charts.Quota(g,r,d,week,week?d.Settings.WeeklyReservePercent:d.Settings.FiveHourReservePercent,null,null,start,end)));
                Add(h);series.Add(h);
            }
            var chosen=new[]{5,15,30,60,1440}[resolution.SelectedIndex];
            var width=TimeSpan.FromMinutes(Math.Max(chosen,Math.Ceiling((end-start).TotalMinutes/150)));
            var n=Math.Clamp((int)Math.Ceiling((end-start)/width),1,150);
            var buckets=Analytics.Bucket(Analytics.Differences(d.Quota,true,TimeSpan.FromMinutes(5)),start,width,n);
            var labels=Enumerable.Range(0,n).Select(i=>Wire.Local(start+width*i).ToString(width.TotalHours>=24?"MM.dd.":"HH:mm",Wire.Hungarian)).ToArray();
            var chart=Section("Heti fogyasztás · pp",$"Globális · {width.TotalMinutes:0} perces felbontás",210,new Plot(150,(g,r)=>Charts.Bars(g,r,buckets,labels,Palette.Teal)));
            Add(chart);series.Add(chart);
            var filtered=d.Local.Where(x=>Wire.Utc(x.TimestampUtc)>=start && Wire.Utc(x.TimestampUtc)<end &&
                (origin.SelectedIndex==0 || (string?)origin.SelectedItem=="Ismeretlen" && x.OriginNodeId is null ||
                 (x.OriginNodeId==d.Settings.Node.NodeId && d.Settings.Node.NodeName==(string?)origin.SelectedItem || d.Nodes.Any(node=>node.NodeId==x.OriginNodeId && node.NodeName==(string?)origin.SelectedItem)))).ToArray();
            var heat=Section("Napi / óránkénti aktivitás","Bélyegzett helyi tokenesemények · helyi idő",212,
                new Plot(140,(g,r)=>DrawHeat(g,r,filtered)));
            Add(heat);series.Add(heat);
            var timeline=Section("Események és napi fiókhasználat","Dátumcímkék a szolgáltatótól",260,
                Grid(["Dátum / idő","Adat","Érték"],d.Daily.Select(x=>new object?[]{x.StartDate,"Fióktoken",x.Tokens})
                    .Concat(d.Gifts.Where(x=>Wire.Utc(x.ObservedAtUtc)>=start && Wire.Utc(x.ObservedAtUtc)<end)
                        .Select(x=>new object?[]{x.ObservedAtUtc,x.EventType,x.CreditCount}))));
            Add(timeline);series.Add(timeline);SizeRows();
        }
        range.SelectedIndexChanged+=(_,_)=>Update();resolution.SelectedIndexChanged+=(_,_)=>Update();
        origin.SelectedIndexChanged+=(_,_)=>Update();a.ValueChanged+=(_,_)=>Update();b.ValueChanged+=(_,_)=>Update();Update();
    }

    private static void DrawHeat(Graphics g,Rectangle r,IEnumerable<UsageEvent> events)
    {
        var grouped=events.Select(x=>(Local:Wire.Utc(x.TimestampUtc) is { } utc?Wire.Local(utc):(DateTimeOffset?)null,Total:x.TotalTokens))
            .Where(x=>x.Local.HasValue && x.Total is >0).GroupBy(x=>(x.Local!.Value.DayOfWeek,x.Local.Value.Hour))
            .ToDictionary(x=>x.Key,x=>x.Sum(y=>y.Total??0));
        var max=Math.Max(1,grouped.Values.DefaultIfEmpty().Max());
        var w=Math.Max(1,(r.Width-43)/24f);var h=Math.Max(1,(r.Height-21)/7f);
        for(var day=0;day<7;day++)
        {
            var week=(DayOfWeek)((day+1)%7);
            var label=Wire.Hungarian.DateTimeFormat.GetAbbreviatedDayName(week);
            Charts.Text(g,label,Palette.Muted,0,day*h,8);
            for(var hour=0;hour<24;hour++)
            {
                var present=grouped.TryGetValue((week,hour),out var total);
                var color=present?Color.FromArgb(45+(int)(210d*total/max),Palette.Teal):Palette.Line;
                Charts.Fill(g,color,new RectangleF(36+hour*w,day*h,Math.Max(1,w-2),Math.Max(1,h-2)));
                if(day==6 && hour%3==0)Charts.Text(g,hour.ToString("00"),Palette.Muted,36+hour*w,7*h+2,8);
            }
        }
    }

    internal static IEnumerable<UsageEvent> RecentModelEvents(DashboardData data, int days, DateTimeOffset? now = null)
    {
        var local = Wire.Local(now ?? DateTimeOffset.UtcNow);
        var from = new DateTimeOffset(local.Date.AddDays(1 - days), local.Offset);
        var until = from.AddDays(days);
        return data.Local.Where(x => Wire.Utc(x.TimestampUtc) >= from && Wire.Utc(x.TimestampUtc) < until);
    }

    private void Models(DashboardData d)
    {
        var metric=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=240};
        metric.Items.AddRange(["Összes token","Bemeneti token","Gyorsítótárazott token","Kimeneti token","Becsült használati kredit"]);metric.SelectedIndex=0;
        var scope=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=250};
        scope.Items.AddRange(["Helyi Codex · 7 naptári nap","Helyi Codex · 30 naptári nap","Natív Codex · teljes élettartam"]);scope.SelectedIndex=0;
        var controls=Card(58);
        var filters=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};
        filters.Controls.AddRange([scope,metric]);controls.Controls.Add(filters);Add(controls);
        Panel? summary=null,groups=null,daily=null;
        void Update()
        {
            summary?.Dispose();groups?.Dispose();daily?.Dispose();
            double? Value(UsageGroup g)=>metric.SelectedIndex switch{1=>g.InputTokens,2=>g.CachedInputTokens,3=>g.OutputTokens,
                4=>g.EstimatedCreditsMicros/1_000_000d,_=>g.TotalTokens};
            var native=d.Native.SelectMany(x=>x.Groups).ToArray();
            var local=scope.SelectedIndex<2;
            var days=scope.SelectedIndex==0?7:30;
            var events=RecentModelEvents(d,days).ToArray();
            var rows=local?events.Select(x=>(x.ModelId??"UNKNOWN",metric.SelectedIndex switch
            {1=>(double?)x.InputTokens,2=>x.CachedInputTokens,3=>x.OutputTokens,4=>null,_=>x.TotalTokens})).ToArray():
                native.Select(x=>(x.ModelId,Value(x))).ToArray();
            var mix=Mix(rows);
            var unit=metric.SelectedIndex==4?"BECSÜLT KREDIT":"TOKEN";
            var lastDay=Wire.Local(DateTimeOffset.UtcNow).Date;
            var basis=local?$"{lastDay.AddDays(1-days):MM.dd.}–{lastDay:MM.dd.} · helyi megfigyelések, helyi idő":"Natív használat · teljes élettartam";
            if (local && metric.SelectedIndex==4) basis+=" · helyi kreditadat nem érhető el";
            summary=Section("Modellmegoszlás",basis,250,
                new Plot(175,(g,r)=>Charts.Models(g,r,mix,unit)));Add(summary);
            groups=Section("Modell, gondolkodási mód és sebesség","Jelentett értékek · hiányzó kategória: UNKNOWN",300,
                Grid(["Modell","Erőfeszítés","Sebesség","Bemenet","Cache","Kimenet","Összes","Becsült kredit"],
                    local?events.GroupBy(x=>(x.ModelId,x.ReasoningEffort,x.Speed)).Select(g=>new object?[]{g.Key.ModelId??"UNKNOWN",
                        g.Key.ReasoningEffort??"UNKNOWN",g.Key.Speed??"UNKNOWN",Sum(g.Select(x=>x.InputTokens)),Sum(g.Select(x=>x.CachedInputTokens)),
                        Sum(g.Select(x=>x.OutputTokens)),Sum(g.Select(x=>x.TotalTokens)),null}):
                    native.GroupBy(x=>(x.ModelId,x.ReasoningEffort,x.Speed)).Select(g=>new object?[]{g.Key.ModelId,g.Key.ReasoningEffort,g.Key.Speed,
                        Sum(g.Select(x=>x.InputTokens)),Sum(g.Select(x=>x.CachedInputTokens)),Sum(g.Select(x=>x.OutputTokens)),Sum(g.Select(x=>x.TotalTokens)),
                        Sum(g.Select(x=>x.EstimatedCreditsMicros))/1_000_000d})));Add(groups);
            daily=Section("Napi modellaktivitás","Időbélyeges helyi események",300,
                Grid(["Helyi nap","Modell","Összes token"],events.GroupBy(x=>(Day:Wire.Utc(x.TimestampUtc) is { } dt?
                    Wire.Local(dt).ToString("yyyy-MM-dd"):"UNKNOWN",Model:x.ModelId??"UNKNOWN")).OrderByDescending(g=>g.Key.Day)
                    .Select(g=>new object?[]{g.Key.Day,g.Key.Model,Sum(g.Select(x=>x.TotalTokens))})));Add(daily);SizeRows();
        }
        metric.SelectedIndexChanged+=(_,_)=>Update();
        scope.SelectedIndexChanged+=(_,_)=>Update();Update();
    }

    private static Control ProjectBars(DashboardData d,IEnumerable<UsageEvent> events)
    {
        var projectRows=events.Where(x=>x.TotalTokens is >0).GroupBy(x=>x.ProjectId)
            .Select(g=>(Name:d.ProjectName(g.Key),Sum:g.Sum(x=>x.TotalTokens??0),Nodes:g.GroupBy(x=>x.OriginNodeId)
                .Select(node=>(Name:d.Nodes.FirstOrDefault(x=>x.NodeId==node.Key)?.NodeName??"UNKNOWN_NODE",Total:node.Sum(x=>x.TotalTokens??0))).ToArray()))
            .OrderByDescending(x=>x.Sum).ToArray();
        return new Plot(215,(g,r)=>
        {
            var max=projectRows.Select(x=>x.Sum).DefaultIfEmpty().Max();
            if(max==0){Charts.Text(g,"Nincs elérhető helyi projektfogyasztás.",Palette.Muted,0,12);return;}
            var i=0;
            foreach(var row in projectRows.Take(Math.Max(1,(r.Height-10)/36)))
            {
                var y=5+i++*36;
                Charts.Text(g,row.Name,Palette.Text,0,y);
                Charts.Text(g,Wire.Number(row.Sum/1000d)+"k",Palette.Muted,r.Width-62,y,8);
                Charts.Fill(g,Palette.Line,new(0,y+19,r.Width-3,8));
                var x=0f;
                foreach(var split in row.Nodes.OrderBy(n=>n.Name))
                {
                    var w=(float)((r.Width-3)*(double)split.Total/max);
                    Charts.Fill(g,Palette.NodeColor(split.Name),new(x,y+19,w,8));x+=w;
                }
            }
        });
    }

    private void Projects(DashboardData d)
    {
        var selector=new ComboBox{Width=220,DropDownStyle=ComboBoxStyle.DropDownList};
        selector.Items.AddRange(["Utolsó 7 nap","Utolsó 30 nap","Utolsó 90 nap","Teljes élettartam"]);selector.SelectedIndex=0;
        var controls=Card(60);
        var projectFilters=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};
        projectFilters.Controls.AddRange([selector,Button("Projektmappák beállítása",()=>OpenPage("Beállítások"))]);
        controls.Controls.Add(projectFilters);Add(controls);
        Panel? bars=null,table=null,mix=null;
        void Update()
        {
            bars?.Dispose();table?.Dispose();mix?.Dispose();
            var days=new[]{7,30,90,365}[selector.SelectedIndex];
            var all=selector.SelectedIndex==3;
            var filtered=d.Local.Where(x=>all || Wire.Utc(x.TimestampUtc)>=DateTimeOffset.UtcNow.AddDays(-days)).ToArray();
            bars=Section("Projektfogyasztás","Időbélyeges helyi események · Színek: eszközök · Szürke: ismeretlen",275,ProjectBars(d,filtered));Add(bars);
            IEnumerable<object?[]> rows;
            if(all && d.Native.Length>0)
                rows=d.Native.GroupBy(x=>(x.ProjectId,x.ComponentId)).Select(g=>new object?[]{d.ProjectName(g.Key.ProjectId),
                    g.Key.ComponentId,g.Count(),Sum(g.SelectMany(x=>x.Groups).Select(x=>x.TotalTokens)),
                    Sum(g.Select(x=>x.EstimatedCreditsMicros))/1_000_000d,null,null,
                    Mix(g.SelectMany(x=>x.Groups).Select(x=>(x.ModelId,(double?)x.TotalTokens))).FirstOrDefault().Name,
                    g.Max(x=>x.ThreadUpdatedAtUtc),"Natív · élettartam","Jelentett"});
            else rows=filtered.GroupBy(x=>(x.ProjectId,x.ComponentId)).Select(g=>new object?[]{d.ProjectName(g.Key.ProjectId),
                g.Key.ComponentId,g.Select(x=>x.ThreadId).Distinct().Count(),Sum(g.Select(x=>x.TotalTokens)),
                null,null,null,g.GroupBy(x=>x.ModelId).OrderByDescending(m=>Sum(m.Select(x=>x.TotalTokens))).First().Key,
                g.Max(x=>x.TimestampUtc),"Helyi időszak","Megfigyelt"});
            table=Section("Projektek és komponensek","Az egyenértékű kvótamezők forrásfüggők",320,
                Grid(["Projekt","Komponens","Chat","Token","Becsült kredit","5 óra %","Heti %","Modell","Aktivitás","Forrás","Lefedettség"],rows));Add(table);
            mix=Section("Projektösszetétel","Helyi modell és gondolkodási mód",245,
                Grid(["Projekt","Modell","Gondolkodási mód","Token"],filtered.GroupBy(x=>(x.ProjectId,x.ModelId,x.ReasoningEffort))
                    .Select(g=>new object?[]{d.ProjectName(g.Key.ProjectId),g.Key.ModelId??"UNKNOWN",g.Key.ReasoningEffort??"UNKNOWN",Sum(g.Select(x=>x.TotalTokens))})));Add(mix);
            SizeRows();
        }
        selector.SelectedIndexChanged+=(_,_)=>Update();Update();
    }

    private static long? Sum(IEnumerable<long?> values)
    {
        var valid=values.OfType<long>().ToArray();
        return valid.Length==0?null:valid.Sum();
    }
    private static string ShortId(string id)=>id.Length>12?id[..12]:id;
    private static DataGridView ChatGrid(DashboardData d,bool top)
    {
        var known=d.Native.Select(x=>x.ThreadId).ToHashSet();
        var items=d.Native.Select(x=>(Id:x.ThreadId,Project:x.ProjectId,Five:x.FiveHourEquivalentPercent,Week:x.WeeklyEquivalentPercent,
                Estimate:x.EstimatedCreditsMicros/1_000_000d,Paid:x.ActualCreditsUsed,Tokens:Sum(x.Groups.Select(g=>g.TotalTokens)),
                Date:x.ThreadUpdatedAtUtc, Source:"Natív · élettartam"))
            .Concat(d.Local.Where(x=>!known.Contains(x.ThreadId??x.SessionId)).GroupBy(x=>x.ThreadId??x.SessionId)
                .Select(g=>(Id:g.Key, Project:g.Select(x=>x.ProjectId).Distinct().Count()==1?g.First().ProjectId:"MULTI_PROJECT",
                Five:(double?)null,Week:(double?)null,Estimate:(double?)null,Paid:(long?)null,
                Tokens:Sum(g.Select(x=>x.TotalTokens)),Date:(string?)g.Max(x=>x.TimestampUtc),Source:"Helyi megfigyelés")))
            .OrderByDescending(x=>x.Tokens);
        var use=(top?items.Take(6):items).ToArray();
        string Title(string id) => d.Titles?.GetValueOrDefault(id) ?? ShortId(id);
        var grid=Grid(top?["Beszélgetés","5h keret %","Heti %","Token"]:["Beszélgetés","Projekt","5h %","Heti %","Becsült kredit","Tényleges kredit","Token","Aktivitás","Forrás"],
            use.Select(x=>top?new object?[]{Title(x.Id),x.Five,x.Week,x.Tokens}:new object?[]{Title(x.Id),
                x.Project=="MULTI_PROJECT"?"MULTI_PROJECT":d.ProjectName(x.Project),x.Five,x.Week,x.Estimate,x.Paid,x.Tokens,x.Date,x.Source}));
        grid.Columns[0].FillWeight=top?175:230;
        for(var i=0;i<use.Length;i++)
        {
            grid.Rows[i].Tag=use[i].Id;
            grid.Rows[i].Cells[0].ToolTipText=$"{Title(use[i].Id)} · {use[i].Id}";
        }
        return grid;
    }

    private void Conversations(DashboardData d)
    {
        var table=ChatGrid(d,false);
        Add(Section("Codex-beszélgetések","A cím a helyi Codex-indexből vagy az App Serverből származik.",410,table));
        var details=new Panel{Dock=DockStyle.Fill};
        Add(Section("Beszélgetés részletei","Válassz egy sort a fenti táblázatban.",260,details));
        void ShowDetails()
        {
            while(details.Controls.Count>0)details.Controls[0].Dispose();
            if (table.CurrentRow?.Tag is not string id) return;
            var thread=d.Native.SingleOrDefault(x=>x.ThreadId==id);
            DataGridView metrics;
            if(thread is null)
            {
                var local=d.Local.Where(x=>(x.ThreadId??x.SessionId)==id);
                metrics=Grid(["Modell","Erőfeszítés","Sebesség","Token","Forrás"],local.GroupBy(x=>(x.ModelId,x.ReasoningEffort,x.Speed))
                    .Select(g=>new object?[]{g.Key.ModelId,g.Key.ReasoningEffort,g.Key.Speed,Sum(g.Select(x=>x.TotalTokens)),"Helyi"}));
            }
            else metrics=Grid(["Modell","Erőfeszítés","Sebesség","Bemenet","Cache","Kimenet","Token","Utolsó mérés"],
                thread.Groups.Select(g=>new object?[]{g.ModelId,g.ReasoningEffort,g.Speed,g.InputTokens,g.CachedInputTokens,
                    g.OutputTokens,g.TotalTokens,thread.ObservedAtUtc}));
            var identity=new FlowLayoutPanel{Dock=DockStyle.Top,Height=34,WrapContents=false};
            identity.Controls.Add(Label(id,9,Palette.Muted));
            identity.Controls.Add(Button("Teljes azonosító másolása",()=>
            {
                try { Clipboard.SetText(id); }
                catch (System.Runtime.InteropServices.ExternalException) { }
            }));
            details.Controls.Add(metrics);details.Controls.Add(identity);
        }
        table.SelectionChanged+=(_,_)=>ShowDetails();
        ShowDetails();
    }

    private void Nodes(DashboardData d)
    {
        var cards=new List<Panel>();
        foreach(var name in new[]{d.Settings.Node.NodeName}.Concat(d.Nodes.Select(x=>x.NodeName)).Distinct())
        {
            var reports=d.Nodes.Where(x=>x.NodeName==name).ToArray();
            var current=reports.OrderByDescending(x=>x.GeneratedAtUtc).FirstOrDefault();
            var local=d.Settings.Node.NodeName==name;
            var at=current?.GeneratedAtUtc;
            var nodeId=local?d.Settings.Node.NodeId:current?.NodeId;
            var state=reports.Length>1?"ÜTKÖZÉS":Wire.Utc(at) is { } time?
                DateTimeOffset.UtcNow-time<=TimeSpan.FromMinutes(10)?"FRISS":"ELAVULT":local?"HELYI":"ISMERETLEN";
            var c=Card(240);
            Flow(c,Label(name+(local?" · Helyi":" · Megosztott"),15,Palette.NodeColor(name),true),
                Label(state,11,Palette.Muted),Label("Utolsó életjel: "+(at??"—"),9,Palette.Muted),
                Label("Utolsó kvótamérés: "+(local?d.Quota.LastOrDefault(x=>x.ObserverNodeId==nodeId)?.MeasuredAtUtc:current?.LastMeasurementAtUtc),9,Palette.Muted),
                Label("Utolsó natív frissítés: "+(current?.LastNativeUsageReadAtUtc??"—"),9,Palette.Muted),
                Label("Utolsó szinkron: "+(current?.LastSuccessfulSyncAtUtc??"—"),9,Palette.Muted),
                Label("Gyűjtő / Codex: "+(local?ReleaseInfo.Version:current?.CollectorVersion??"—")+" / "+(current?.CodexVersion??"—"),9,Palette.Muted),
                Label($"Várakozó feltöltés: {(local?d.Pending:current?.PendingUploadCount)?.ToString()??"—"}",9,Palette.Muted),
                Label("Ellenőrzött eredetű token: "+(nodeId is null?"—":Sum(d.Local.Where(x=>x.OriginNodeId==nodeId).Select(x=>x.TotalTokens))?.ToString()??"—"),9,Palette.Muted));
            cards.Add(c);
        }
        foreach(var card in cards) Add(card);
        Add(Section("Szolgáltatók","Az elavult életjel önmagában nem jelent kikapcsolt gépet.",290,
            Grid(["Forrás","Állapot","Részlet","Megfigyelés ideje"],d.Diagnostics.Select(x=>new object?[]{x.Provider,x.Status,x.Detail,x.ObservedAtUtc}))));
    }

    private static Control EventList(DashboardData d)
    {
        var holder=new Panel{BackColor=Palette.Panel};
        var upcoming=new List<Control>{Label("◇ Következő események",12,Palette.Text,true)};
        var rows=new List<(DateTimeOffset When,string Title,Color Color)>();
        if(d.Current?.Reset(false) is { } five)rows.Add((five,"Normál 5h reset",Palette.Blue));
        if(d.Current?.Reset(true) is { } week)rows.Add((week,"Normál heti reset",Palette.Muted));
        foreach(var c in d.Current?.ManualResetCredits??[])
            if(Wire.Utc(c.ExpiresAtUtc) is { } expiry)rows.Add((expiry,"Ajándék lejárata",Palette.Gold));
        foreach(var plan in d.Plans)
            if(Wire.Utc(plan.ScheduledAtUtc) is { } at)rows.Add((at,plan.EventType=="GIFT_EXPECTED"?"Várható ajándék":"Tervezett ajándék reset",Palette.Gold));
        foreach(var row in rows.Where(x=>x.When>DateTimeOffset.UtcNow).OrderBy(x=>x.When))
            upcoming.Add(Label($"▪  {row.Title}   {Wire.Local(row.When):MM-dd HH:mm}",9,row.Color));
        Flow(holder,upcoming.ToArray());return holder;
    }

    private void Gifts(DashboardData d)
    {
        Add(Columns(150,[1,1],GiftKpi(d),Section("Események","Helyi idő",150,EventList(d))));
        var gifts=d.Current?.ManualResetCredits??[];
        Add(Section("Elérhető ajándékok","A lista a Codex válaszában szereplő tételeket mutatja.",210,
            Grid(["Lejárat","Hátralévő idő","Állapot"],gifts.Select(x=>
            {
                var time=Wire.Utc(x.ExpiresAtUtc);
                return new object?[]{time is { } t?Wire.Local(t).ToString("yyyy-MM-dd HH:mm zzz"):null,
                    time is { } expiry?Countdown(expiry):null,x.ExpiryStatus};
            }))));
        var edit=Card(158);
        var inputs=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true};
        var planPicker=new ComboBox{Width=190,DropDownStyle=ComboBoxStyle.DropDownList};
        planPicker.Items.Add("Új terv");
        foreach(var p in d.Plans)planPicker.Items.Add($"{p.EventType} · {p.ScheduledAtUtc}");
        planPicker.SelectedIndex=0;
        var when=new DateTimePicker{Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm",Value=Wire.Local(DateTimeOffset.UtcNow.AddHours(1)).DateTime,Width=160};
        var week=new CheckBox{Text="Heti",Checked=true,AutoSize=true};
        var arrival=new CheckBox{Text="Bejelentett jövőbeli érkezés",AutoSize=true};
        var effect=new CheckBox{Text="Ismert feltételezett resetérték",AutoSize=true};
        var assumed=Number(0,100,0,1);var rate=Number(0,240,0,1);
        var calc=Label("",10,Palette.Gold,true);
        void Calculated()
        {
            var now=d.Current?.Time??DateTimeOffset.UtcNow;
            var target=new DateTimeOffset(when.Value,TimeSpan.FromHours(3));
            var current=d.Current?.Remaining(week.Checked);
            var forecast=current is int value?Analytics.Predict(value,week.Checked?d.Settings.WeeklyReservePercent:d.Settings.FiveHourReservePercent,
                (target-now).TotalHours,(double)rate.Value/24):null;
            calc.Text=$"Esemény előtt: {Wire.Number(forecast?.Remaining)}%   ·   Biztonságosan elkölthető: {Wire.Number(forecast?.Budget)} pp";
        }
        week.CheckedChanged+=(_,_)=>Calculated();when.ValueChanged+=(_,_)=>Calculated();rate.ValueChanged+=(_,_)=>Calculated();
        void Save(bool cancel)
        {
            var chosen=planPicker.SelectedIndex>0?d.Plans[planPicker.SelectedIndex-1]:null;
            if(cancel && chosen is null)return;
            service.PlanGift(new DateTimeOffset(when.Value,TimeSpan.FromHours(3)),week.Checked,
                effect.Checked&&!arrival.Checked?(double)assumed.Value:null,arrival.Checked,chosen?.PlanId,chosen?.EventId,cancel);
            _=LoadData();
        }
        planPicker.SelectedIndexChanged+=(_,_)=>
        {
            if(planPicker.SelectedIndex==0)return;
            var selectedPlan=d.Plans[planPicker.SelectedIndex-1];
            if(Wire.Utc(selectedPlan.ScheduledAtUtc) is { } date)when.Value=Wire.Local(date).DateTime;
            week.Checked=selectedPlan.AffectedWindow=="weekly";arrival.Checked=selectedPlan.EventType=="GIFT_EXPECTED";
            effect.Checked=selectedPlan.RemainingAfterPercent.HasValue;
            if(selectedPlan.RemainingAfterPercent is double value)assumed.Value=(decimal)value;
        };
        inputs.Controls.AddRange([planPicker,when,week,arrival,effect,assumed,Label("pp/nap",9,Palette.Muted),rate,
            Button("Terv mentése",()=>Save(false)),Button("Terv törlése",()=>Save(true)),calc]);
        edit.Controls.Add(inputs);Calculated();Add(edit);
        Add(Section("Ajándék- és resetelőzmények","A párhuzamos tervverziók megmaradnak.",260,
            Grid(["Megfigyelés","Esemény","Tervezett idő","Állapot","Darab"],d.Gifts.Reverse().Select(x=>new object?[]{
                x.ObservedAtUtc,x.EventType,x.ScheduledAtUtc,x.Status,x.CreditCount}))));
    }

    private void Settings(DashboardData d)
    {
        var s=d.Settings;
        var panel=Card(760);
        var flow=new BufferedFlow{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        var node=new TextBox{Width=280,Text=s.Node.NodeName};
        TextBox Input(string? value)=>new(){Text=value??"",Width=480,BackColor=Palette.Bg,ForeColor=Palette.Text};
        var scope=Input(s.QuotaScopeId);var home=Input(s.CodexHome);var exe=Input(s.CodexExecutable);
        var root=Input(s.ProjectRoot);var rootId=Input(s.ProjectRootId);
        var a=Number(0,100,s.WeeklyReservePercent,0);var b=Number(0,100,s.FiveHourReservePercent,0);
        var scan=Number(15,3600,s.SessionPollSeconds,0);var sync=Number(60,3600,s.SharedSyncSeconds,0);
        CheckBox Flag(string title,bool value)=>new(){Text=title,Checked=value,AutoSize=true,Margin=new Padding(0,2,0,3)};
        var local=Flag("Helyi JSONL-gyűjtés",s.LocalSessionReaderEnabled);
        var native=Flag("Natív Codex-használat",s.NativeUsageEnabled);
        var share=Flag("OpenAI Dots Híd · opcionális megosztás",s.TelemetrySyncEnabled);
        var sharedFolder=Input(s.SharedFolder);
        var usageDetails=Flag("Részletes projekt- és használati adatok megosztása",s.ShareUsageDetails);
        var alerts=Flag("Tálcaértesítések",s.Alerts);
        var alertFlags = ObservatoryService.AlertKinds.Select(kind => (kind.Id,
            Check: Flag(kind.Label, !(s.DisabledAlerts ?? []).Contains(kind.Id)))).ToArray();
        string? startupPath;
        try{startupPath=AutoStartService.RegisteredExecutable;}catch(System.Security.SecurityException){startupPath=null;}
        var startup=Flag("Indítás a Windowsszal",startupPath is not null);
        var message=Label(s.ScopePaused?"Fiókváltás észlelve. Új kvótakör szükséges.":"",9,Palette.Amber,true);
        var mapping=Input("");var mappingId=Input("");var mappingName=Input("");
        void Pair(string label,Control control){flow.Controls.Add(Label(label,9,Palette.Muted));flow.Controls.Add(control);}
        flow.Controls.Add(Label("Gépazonosító, gyűjtés és megosztás",14,Palette.Text,true));
        Pair("Gép",node);Pair("Közös kvótakör",scope);Pair("Codex home",home);Pair("Codex EXE · üresen automatikus keresés",exe);
        flow.Controls.Add(Button("Automatikus Codex-keresés",()=>exe.Clear()));
        void Browse(TextBox field)
        {
            using var dialog = new FolderBrowserDialog { SelectedPath = field.Text, ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) == DialogResult.OK) field.Text = dialog.SelectedPath;
        }
        Pair("Helyi projektgyökér",root);flow.Controls.Add(Button("Projektgyökér kiválasztása…",()=>Browse(root)));
        Pair("Közös gyökér-azonosító",rootId);
        Pair("Heti tartalék %",a);Pair("5 órás tartalék %",b);Pair("Helyi olvasási időköz · másodperc",scan);Pair("Megosztás időköze · másodperc",sync);
        flow.Controls.AddRange([local,native,share,usageDetails]);
        Pair("Google Drive / Dropbox / OneDrive / más helyi szinkronmappa",sharedFolder);
        flow.Controls.Add(Button("Megosztott mappa kiválasztása…",()=>Browse(sharedFolder)));
        flow.Controls.AddRange([alerts,startup,message]);
        foreach (var item in alertFlags) flow.Controls.Add(item.Check);
        flow.Controls.Add(Button("Beállítások mentése",()=>
        {
            try
            {
                var name=node.Text.Trim();
                if(string.IsNullOrWhiteSpace(name) || name.Length>64) throw new ArgumentException("Adj meg legfeljebb 64 karakteres eszköznevet.");
                if(share.Checked && (!Path.IsPathFullyQualified(sharedFolder.Text) || !Directory.Exists(sharedFolder.Text))) throw new ArgumentException("Válassz létező megosztott mappát.");
                if(s.ScopePaused || scope.Text.Trim()!=s.QuotaScopeId) service.ConfirmScope(scope.Text.Trim());
                var current=service.Settings;
                service.Save(current with {Node=current.Node with { NodeName=name,NodeLabel="Local" },
                    CodexHome=Blank(home.Text),CodexExecutable=Blank(exe.Text),ProjectRoot=Blank(root.Text),ProjectRootId=Blank(rootId.Text)??"PROJECTS",
                    LocalSessionReaderEnabled=local.Checked,NativeUsageEnabled=native.Checked,
                    TelemetrySyncEnabled=share.Checked,SharedFolder=Blank(sharedFolder.Text),ShareUsageDetails=usageDetails.Checked,Alerts=alerts.Checked,WeeklyReservePercent=(int)a.Value,FiveHourReservePercent=(int)b.Value,
                    SessionPollSeconds=(int)scan.Value,SharedSyncSeconds=(int)sync.Value,
                    DisabledAlerts=alertFlags.Where(x=>!x.Check.Checked).Select(x=>x.Id).ToArray()});
                var currentStartup = AutoStartService.RegisteredExecutable;
                if (startup.Checked ? !string.Equals(currentStartup, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) :
                    currentStartup is not null) AutoStartService.SetEnabled(startup.Checked);
                weeklyReserve=fiveReserve=null;message.Text="Mentve.";
            }
            catch(Exception error) when(error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Security.SecurityException){message.Text=error.Message;}
        }));
        flow.Controls.Add(Button("Helyi előzmények és projektek újraolvasása",()=>Import(false)));
        flow.Controls.Add(Button("Natív történeti import",()=>Import(true)));
        flow.Controls.Add(Button("Szinkronizálás most",()=>Work(service.SyncAsync)));
        Pair("Projekt-hozzárendelés · teljes helyi mappa",mapping);
        flow.Controls.Add(Button("Projektmappa kiválasztása…",()=>Browse(mapping)));
        Pair("Közös projektazonosító",mappingId);Pair("Projektnév",mappingName);
        flow.Controls.Add(Button("Projekt-hozzárendelés mentése",()=>
        {
            try{service.MapProject(mapping.Text.Trim(),mappingId.Text.Trim(),mappingName.Text.Trim());Import(false);}
            catch(ArgumentException ex){message.Text=ex.Message;}
        }));
        flow.Controls.Add(Label("Magyar · sötét megjelenés · Helyi idő",9,Palette.Muted));
        panel.Height = flow.Controls.Cast<Control>().Sum(item=>item.PreferredSize.Height+item.Margin.Vertical)+panel.Padding.Vertical+24;
        panel.Controls.Add(flow);Add(panel);
        async void Work(Func<Task> task){message.Text="Folyamatban…";await task();if(!message.IsDisposed)message.Text="Befejezve. Részletek a Gépek oldalon.";}
        void Import(bool isNative)=>Work(isNative?()=>service.CollectNativeAsync(true):()=>service.ImportLocalAsync(true));
        static string? Blank(string text)=>string.IsNullOrWhiteSpace(text)?null:text.Trim();
    }
}
