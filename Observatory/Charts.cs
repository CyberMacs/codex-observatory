using System.Drawing.Drawing2D;
using System.Globalization;

namespace OpenAIWorkTank.Observatory;

internal static class Palette
{
    internal static readonly Color Bg = Color.FromArgb(0x10,0x18,0x20), Panel=Color.FromArgb(0x19,0x26,0x30),
        Line=Color.FromArgb(0x31,0x43,0x4f), Text=Color.FromArgb(0xe3,0xea,0xf0), Muted=Color.FromArgb(0x94,0xa3,0xb8),
        Teal=Color.FromArgb(0x41,0xc5,0xb2), Blue=Color.FromArgb(0x73,0x9d,0xe8), Gold=Color.FromArgb(0xdd,0xb7,0x5d),
        Amber=Color.FromArgb(0xd9,0xa4,0x41), Red=Color.FromArgb(0xf1,0x5b,0x64), Purple=Color.FromArgb(0xa7,0x8b,0xfa);
    internal static readonly Color[] Series = [Blue, Color.FromArgb(0xfa,0x91,0x45),Color.FromArgb(0x69,0xc7,0x7a),Purple,Teal,Gold];
    internal static Color NodeColor(string? name) => name is null || name == "UNKNOWN" ? Muted : ((Wire.Id(name)[0] & 1) == 0 ? Teal : Blue);
}

internal sealed class Plot : Control
{
    private readonly Action<Graphics, Rectangle> draw;
    public Plot(int height, Action<Graphics, Rectangle> draw)
    {
        this.draw = draw;
        Height = height; Dock = DockStyle.Top; BackColor = Palette.Panel;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        draw(e.Graphics, ClientRectangle);
    }
}

internal static class Charts
{
    internal static void Line(Graphics g, Color color, float width, float a, float b, float c, float d, bool dashed = false)
    {
        using var pen = new Pen(color,width) { DashStyle = dashed ? DashStyle.Dash : DashStyle.Solid };
        g.DrawLine(pen,a,b,c,d);
    }
    internal static void Text(Graphics g, string text, Color color, float x, float y, float size = 9, bool bold = false)
    {
        using var brush = new SolidBrush(color);
        using var font = new Font("Segoe UI",size,bold ? FontStyle.Bold : FontStyle.Regular);
        g.DrawString(text,font,brush,x,y);
    }
    internal static void Fill(Graphics g, Color color, RectangleF rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using var brush = new SolidBrush(color); g.FillRectangle(brush,rect);
    }
    internal static void Dot(Graphics g, Color color, float x, float y, float radius)
    {
        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, x - radius, y - radius, radius * 2, radius * 2);
    }
    internal static void Diamond(Graphics g, Color color, float x, float y)
    {
        using var pen = new Pen(color, 1.8f);
        g.DrawPolygon(pen, [new PointF(x,y-5),new PointF(x+5,y),new PointF(x,y+5),new PointF(x-5,y)]);
    }

    internal static void Quota(Graphics g, Rectangle rect, DashboardData data, bool weekly, int reserve,
        double? rate, GiftEvent? planned, DateTimeOffset? customStart = null, DateTimeOffset? customEnd = null)
    {
        var latest = data.Current;
        var now = latest?.Time ?? DateTimeOffset.UtcNow;
        var reset = latest?.Reset(weekly);
        var cycle = weekly ? TimeSpan.FromDays(7) : TimeSpan.FromHours(5);
        var end = customEnd ?? (reset > now ? reset.Value : now);
        var start = customStart ?? end - cycle;
        if (start >= end) return;
        var grid = new RectangleF(48, 24, Math.Max(1,rect.Width - 65), Math.Max(1,rect.Height - 67));
        float X(DateTimeOffset time) => grid.Left + grid.Width * (float)((time-start)/(end-start));
        float Y(double value) => grid.Bottom - grid.Height*(float)(value/100);
        bool Inside(DateTimeOffset value) => value >= start && value <= end;
        Fill(g,Color.FromArgb(17,Palette.Red),new RectangleF(grid.X,Y(reserve),grid.Width, grid.Bottom-Y(reserve)));
        for (var level=0;level<=100;level+=20)
        {
            Text(g,$"{level}%",Palette.Muted,2,Y(level)-8);
            Line(g,Palette.Line,1,grid.Left,Y(level),grid.Right,Y(level),true);
        }
        var range = end-start;
        for (var i=0;i<=6;i++)
        {
            var time = start + range * (i/6d);
            var label = Wire.Local(time).ToString(range.TotalDays >= 1 ? "MM.dd." : "HH:mm", Wire.Hungarian);
            var x = X(time);
            Line(g,Palette.Line,1,x,grid.Top,x,grid.Bottom,true);
            Text(g,label,Palette.Muted,Math.Clamp(x-14,0,Math.Max(0,rect.Width-42)),grid.Bottom+6);
        }
        Line(g,Palette.Red,2,grid.Left,Y(reserve),grid.Right,Y(reserve));
        Text(g,$"{reserve}% TARTALÉK",Palette.Red,Math.Max(grid.Left,grid.Right-106),Y(reserve)-18,8,true);
        if (customStart is null && reset is not null)
        {
            Line(g,Palette.Muted,1.4f,grid.Left,grid.Top,grid.Right,Y(reserve),true);
            if (Inside(reset.Value)) Line(g,Palette.Blue,1.3f,X(reset.Value),grid.Top,X(reset.Value),grid.Bottom,true);
        }
        var tint = weekly ? Palette.Teal : Palette.Blue;
        var points = data.Quota.Where(x => Inside(x.Time) && x.Remaining(weekly) is not null).ToArray();
        foreach (var point in points) Dot(g,tint,X(point.Time),Y(point.Remaining(weekly)!.Value),2);
        foreach(var (a,b) in points.Zip(points.Skip(1)))
        {
            if (!Analytics.Comparable(a,b,weekly,TimeSpan.FromMinutes(5)))
            {
                if (b.Remaining(weekly) > a.Remaining(weekly) && b.Reset(weekly) == a.Reset(weekly))
                    Text(g,"?",Palette.Amber,X(b.Time),Y(b.Remaining(weekly)!.Value)-17,10,true);
                continue;
            }
            var v=a.Remaining(weekly)!.Value; var w=b.Remaining(weekly)!.Value;
            Fill(g,Color.FromArgb(18,tint),new RectangleF(X(a.Time),Y(v),X(b.Time)-X(a.Time),grid.Bottom-Y(v)));
            Line(g,tint,2.8f,X(a.Time),Y(v),X(b.Time),Y(v));
            Line(g,tint,2.8f,X(b.Time),Y(v),X(b.Time),Y(w));
        }
        if (latest?.Remaining(weekly) is not int current || !Inside(now))
        {
            Text(g,"Nincs mért kvótaadat ehhez az időszakhoz.",Palette.Muted,grid.Left+10,grid.Top+12);
            return;
        }
        Line(g,tint,1,X(now),grid.Top,X(now),grid.Bottom,true);
        Dot(g,tint,X(now),Y(current),4.5f);
        Text(g,$"{current}%",tint,Math.Min(X(now)+8,grid.Right-34),Y(current)-22,12,true);
        Text(g,"MOST",tint,Math.Min(X(now)-10,grid.Right-35),grid.Bottom+22,8,true);
        foreach (var expiry in latest.ManualResetCredits ?? [])
        {
            if (Wire.Utc(expiry.ExpiresAtUtc) is not { } at || !Inside(at)) continue;
            Line(g,Palette.Gold,1,X(at),grid.Top+10,X(at),grid.Bottom,true);
            Diamond(g,Palette.Gold,X(at),grid.Top+10);
        }
        foreach (var gift in data.Gifts.Where(x => x.EventType == "NORMAL_RESET" && x.AffectedWindow == (weekly ? "weekly" : "five_hour")))
            if (Wire.Utc(gift.ScheduledAtUtc) is { } at && Inside(at))
                Line(g,Palette.Blue,1.3f,X(at),grid.Top,X(at),grid.Bottom,true);
        if (rate is { } vRate && customStart is null)
        {
            DrawScenario(now,end,current,Palette.Amber);
            if (planned is { } plan && Wire.Utc(plan.ScheduledAtUtc) is { } when && when > now && Inside(when))
            {
                var p = Math.Max(0,current-vRate*(when-now).TotalHours);
                Diamond(g,Palette.Gold,X(when),grid.Top+6);
                Line(g,Palette.Gold,1,X(when),grid.Top,X(when),grid.Bottom,true);
                Text(g,"TERVEZETT RESET",Palette.Gold,Math.Min(grid.Right-105,X(when)+7),grid.Top-19,8,true);
                Dot(g,Palette.Gold,X(when),Y(p),4);
                if (plan.RemainingAfterPercent is { } after)
                {
                    Line(g,Palette.Gold,2,X(when),Y(p),X(when),Y(after),true);
                    DrawScenario(when,end,after,Palette.Gold);
                }
            }
            void DrawScenario(DateTimeOffset a, DateTimeOffset b, double initial, Color color)
            {
                var hours = (b-a).TotalHours;
                var first = vRate <= 0 ? hours : Math.Min(hours,initial/vRate);
                var middle = a.AddHours(first);
                var value = Math.Max(0,initial-vRate*first);
                Line(g,color,2,X(a),Y(initial),X(middle),Y(value),true);
                if (middle < b) Line(g,color,2,X(middle),Y(0),X(b),Y(0),true);
            }
        }
    }

    internal static void Bars(Graphics g, Rectangle rect, double?[] buckets, string[] labels, Color color)
    {
        var r = new RectangleF(34,12,Math.Max(1,rect.Width-45),Math.Max(1,rect.Height-41));
        var ceiling=Math.Max(1,buckets.Max()??0);
        for(var i=0;i<=2;i++)
        {
            var y=r.Bottom-r.Height*i/2;
            Line(g,Palette.Line,1,r.Left,y,r.Right,y,true);
            Text(g,Wire.Number(ceiling*i/2),Palette.Muted,0,y-8,8);
        }
        if (buckets.All(x=>x is null)) Text(g,"Nincs megfigyelt fogyasztás erre az időszakra.",Palette.Muted,r.Left+8,r.Top+14);
        var size=r.Width/buckets.Length;
        for(var i=0;i<buckets.Length;i++)
        {
            if (buckets[i] is { } value)
            {
                var height=Math.Max(1,(float)(r.Height*value/ceiling));
                Fill(g,value>=ceiling*.95 && value>0?Palette.Amber:color,
                    new RectangleF(r.Left+i*size+size*.2f,r.Bottom-height,size*.6f,height));
            }
            if(labels.Length>i && (buckets.Length<14 || i%Math.Max(1,buckets.Length/10)==0))
                Text(g,labels[i],Palette.Muted,r.Left+i*size,r.Bottom+5,8);
        }
    }

    internal static void Models(Graphics g,Rectangle rect,IReadOnlyList<(string Name,double Value)> series,string unit)
    {
        var total=series.Sum(x=>x.Value);
        if(total<=0){ Text(g,"Nincs elérhető modellhasználati adat.",Palette.Muted,1,18); return; }
        var diameter=Math.Min(112,Math.Min(rect.Width/3,rect.Height-18));
        if(diameter<40)return;
        var circle=new RectangleF(10,10,diameter,diameter);
        var angle=-90f;
        for(var i=0;i<series.Count;i++)
        {
            var sweep=(float)(360*series[i].Value/total);
            using var pen=new Pen(Palette.Series[i%Palette.Series.Length],13);
            g.DrawArc(pen,circle,angle,Math.Max(0,sweep-1));
            angle+=sweep;
        }
        Text(g,Wire.Number(total/ (total>=1_000_000 ? 1_000_000:1))+(total>=1_000_000?" M":""),Palette.Text,diameter/4,diameter/2-6,14,true);
        Text(g,unit,Palette.Muted,diameter/4,diameter/2+16,8);
        for(var i=0;i<series.Count && 12+i*22<rect.Height-8;i++)
        {
            var row=series[i];var top=12+i*22;var left=diameter+25;
            Fill(g,Palette.Series[i%Palette.Series.Length],new(left,top+4,8,8));
            Text(g,row.Name,Palette.Text,left+14,top);
            Text(g,Wire.Number(row.Value/total*100)+"%",Palette.Text,rect.Width-48,top,9,true);
        }
    }
}
