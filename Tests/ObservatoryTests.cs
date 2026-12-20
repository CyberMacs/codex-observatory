using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using OpenAIWorkTank.Bridge;
using OpenAIWorkTank.Observatory;
using OpenAIWorkTank.Codex;
using OpenAIWorkTank.Services;

internal static class ObservatoryTests
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "observatory-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var store = new TelemetryRepository(Path.Combine(root, "test.sqlite"));
        var home = new Node(Guid.NewGuid().ToString("D"), "NODE-A", "Home");
        var office = new Node(Guid.NewGuid().ToString("D"), "NODE-B", "Office");
        var settings = new Preferences(home, AccountBinding: "synthetic-account", TelemetrySyncEnabled: true);
        var time = DateTimeOffset.Parse("2026-12-15T08:19:45Z");
        var then = Wire.Iso(time);
        var end = Wire.Iso(time.AddHours(4));
        var old = new Observation("quotaA", home.NodeId, settings.QuotaScopeId, then, "existing_quota_reader",
            "fresh", 97, end, 59, end, 1, [new(end, "known")]);
        using var two = JsonDocument.Parse("""{"rateLimitResetCredits":{"availableCount":2,"credits":[{"expiresAt":1798259194}]}}""");
        using var zero = JsonDocument.Parse("""{"rateLimitResetCredits":{"availableCount":0,"credits":[]}}""");
        using var missing = JsonDocument.Parse("{}");
        Check(RateLimitParser.ReadManualResets(two.RootElement).Count==2 &&
            RateLimitParser.ReadManualResets(zero.RootElement).Count==0 &&
            RateLimitParser.ReadManualResets(missing.RootElement).Count is null,
            "gift count remains dynamic with zero and unavailable distinguished");
        var also = old with { EventId = "quotaB", ObserverNodeId = office.NodeId };
        var later = old with { EventId = "quotaC", MeasuredAtUtc = Wire.Iso(time.AddMinutes(2)), WeeklyRemainingPercent = 54 };
        var reset = later with { MeasuredAtUtc = Wire.Iso(time.AddMinutes(3)), WeeklyRemainingPercent = 100, WeeklyResetsAtUtc = Wire.Iso(time.AddDays(7)) };
        var deadline = old with { WeeklyResetsAtUtc = Wire.Iso(time.AddHours(1)),
            ManualResetsRemaining = 2, ManualResetCredits = [new(Wire.Iso(time.AddHours(1)), "known"), new(null, "unavailable")] };
        var notices = ObservatoryService.DeadlineNotices(deadline, null, time).ToArray();
        Check(notices.Length==2 && notices.Any(x=>x.Key.StartsWith("weekly-reset/")) &&
            notices.Any(x=>x.Key.EndsWith("/1")) &&
            !ObservatoryService.DeadlineNotices(deadline with { Status="cached" }, null, time).Any() &&
            !ObservatoryService.DeadlineNotices(deadline, null, time.AddHours(1)).Any(),
            "one-hour notices respect fresh verified deadlines and expiry");
        var merged = Analytics.MergeQuota([old,also,later,reset],settings.QuotaScopeId);
        Check(merged.Length==3 && Analytics.Differences(merged,true,TimeSpan.FromMinutes(5)).Single().Points==5,"shared quota and reset boundary");
        store.Commit(Cell.Of("quota_snapshots",old.EventId,then,old),Cell.Of("quota_snapshots",old.EventId,then,old));
        Check(store.Read<Observation>("quota_snapshots").Length==1,"SQLite idempotence and valid records");
        var forecast=Analytics.Predict(54,20,31,20d/24);
        Check(forecast.Budget==34 && Math.Abs(forecast.Remaining!.Value-28.1666667)<.001 && Math.Abs(forecast.Daily!.Value-26.32258)<.001,
            "documented forecast arithmetic");
        Check(Analytics.Delta(null,10000).Delta is null && Analytics.Delta(10000,14000).Delta==4000 &&
            Analytics.Delta(14000,13000).Quality=="provider_correction","native counter corrections");
        using var input=JsonDocument.Parse("""
            {"threadUsage":{"threadId":"test-thread","estimatedUsageCreditsMicros":2000000,
              "fiveHourEquivalentPercent":202.7,"groups":[{"model":"future-model","totalTokens":14000,
              "reasoningEffort":"high","speed":"standard"}],"preview":"synthetic-secret"}}
            """);
        var thread=new NativeThread("test-thread",then,null);
        var native=NativeUsageProvider.Parse(input.RootElement,thread,settings,then)!;
        Check(native.Groups.Single().ModelId=="future-model" && native.FiveHourEquivalentPercent==202.7 &&
            native.WeeklyEquivalentPercent is null && !Wire.Encode(native).Contains("synthetic-secret") &&
            Analytics.LatestThreads([native,native with {ObserverNodeId=office.NodeId}]).Single().Groups[0].TotalTokens==14000,
            "native typed groups, privacy and dual-node deduplication");

        var path=Path.Combine(root,"sample.jsonl");
        var prefix=Wire.Encode(new{timestamp=then,type="session_meta",payload=new{id="session",cwd=@"C:\private\Secret",preview="private prompt"}})+"\n";
        string Token(int total,string at)=>Wire.Encode(new{timestamp=at,type="event_msg",payload=new{type="token_count",
            info=new{total_token_usage=new{total_tokens=total,input_tokens=total}}}})+"\n";
        File.WriteAllText(path,prefix+Token(100,then)+Token(150,Wire.Iso(time.AddMinutes(1))).TrimEnd('\n'),Encoding.UTF8);
        var sessions=new SessionReader(store);
        Check(sessions.ImportFile(new FileInfo(path),settings,CancellationToken.None)==0,"partial JSONL has no committed event");
        File.AppendAllText(path,"\n");
        Check(sessions.ImportFile(new FileInfo(path),settings,CancellationToken.None)==1,"incremental JSONL delta");
        var copied=Path.Combine(root,"copy.jsonl");File.Copy(path,copied);
        sessions.ImportFile(new FileInfo(copied), settings with {Node=office},CancellationToken.None);
        var local=Analytics.MergeEvents(store.Read<UsageEvent>("local_usage_events"));
        Check(local.Length==1 && local[0].TotalTokens==50 && local[0].OriginNodeId is null &&
            !Wire.Encode(local).Contains("private",StringComparison.OrdinalIgnoreCase),"copied sessions and privacy allowlist");
        var localProject = new Project("project-fixture", "Teszt projekt");
        var alias = new SessionReader.ProjectAlias(@"C:\private\Secret", localProject);
        store.Commit(Cell.Of("project_aliases","fixture",then,alias));
        sessions.ImportFile(new FileInfo(path),settings,CancellationToken.None);
        var corrected = store.Read<UsageEvent>("local_usage_events");
        Check(corrected.Length==1 && corrected[0].EventId==local[0].EventId &&
            corrected[0].ProjectId==localProject.ProjectId && corrected[0].TotalTokens==50,
            "project mapping replays existing events without duplicate usage");

        var threadId = Guid.NewGuid().ToString("D");
        using var namedThread = JsonDocument.Parse("""{"name":"  Natív   cím  ","preview":"do not use"}""");
        using var unnamedThread = JsonDocument.Parse("""{"name":null,"preview":"do not use"}""");
        Check(NativeUsageProvider.ReadThreadTitle(namedThread.RootElement)=="Natív cím" &&
            NativeUsageProvider.ReadThreadTitle(unnamedThread.RootElement) is null,
            "native thread titles use the reported name only");
        File.WriteAllLines(Path.Combine(root,"session_index.jsonl"), [
            Wire.Encode(new { id = threadId, thread_name = "Helyi cím", updated_at = then }), "{"
        ]);
        Check(sessions.ThreadTitles(settings with { CodexHome=root }).GetValueOrDefault(threadId)=="Helyi cím",
            "read local Codex thread titles despite partial trailing lines");

        await VerifyFolderRoundTrip(root, settings, old);

        using var client = new CodexAppServerClient(new LogService(headless: true), monitor: false);
        using var services = new ObservatoryService(Path.Combine(root,"desktop"),
            new LocalBridge(Path.Combine(root,"bridge")),client,startWorkers:false);
        using var form = new ObservatoryWindow(services);
        var model = new DashboardData(settings, merged, [native], local, [], [], [], [], [], 0);
        var rangeEdge = new DateTimeOffset(new DateTime(2026,12,10),TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026,12,10)));
        var calendar = model with { Local = [
            local[0] with { TimestampUtc = Wire.Iso(rangeEdge.AddSeconds(-1)) },
            local[0] with { TimestampUtc = Wire.Iso(rangeEdge) }
        ] };
        Check(ObservatoryWindow.RecentModelEvents(calendar,7,rangeEdge.AddDays(6).AddHours(12)).Single().TimestampUtc==Wire.Iso(rangeEdge),
            "model window starts at local calendar midnight");
        form.Size = form.MinimumSize;
        foreach(var page in new[]{"Áttekintés","Előzmények","Modellek","Projektek","Beszélgetések","Gépek","Ajándékok","Beállítások"})
        {
            form.RenderFixture(model,page);
            form.PerformLayout();
            using var bitmap=new Bitmap(form.Width,form.Height);
            form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));
            if (page=="Áttekintés")
            {
                static IEnumerable<Control> Children(Control parent) =>
                    parent.Controls.Cast<Control>().SelectMany(child=>Children(child).Prepend(child));
                var buttons = Children(form).OfType<Button>().Where(button=>button.Text is "Heti" or "5 órás").ToArray();
                Check(buttons.Length==2 && buttons.All(button=>button.Parent!.ClientRectangle.Contains(button.Bounds)) &&
                    buttons[0].Top==buttons[1].Top, "quota buttons fit on one row at minimum window width");
            }
        }
        Check(true,"WinForms renders all eight views with fixture data");
    }
    private static async Task VerifyFolderRoundTrip(string root, Preferences settings, Observation sample)
    {
        var folder=Path.Combine(root,"shared");
        Directory.CreateDirectory(folder);
        settings=settings with {AccountBinding=new string('A',64),SharedFolder=folder,TelemetrySyncEnabled=true};
        using var homeDb=new TelemetryRepository(Path.Combine(root,"folder-a.sqlite"));
        using var peerDb=new TelemetryRepository(Path.Combine(root,"folder-b.sqlite"));
        var peer=new Node(Guid.NewGuid().ToString("D"),"NODE-B","Office");
        var peerSettings=settings with {Node=peer};
        homeDb.Commit(Cell.Of("quota_snapshots",sample.EventId,sample.MeasuredAtUtc,sample));
        var usage = new UsageEvent("test-usage",settings.QuotaScopeId,settings.Node.NodeId,null,"test-session",null,null,null,
            sample.MeasuredAtUtc,"test-project",null,"test-model",null,null,10,0,2,0,12);
        homeDb.Commit(Cell.Of("local_usage_events",usage.EventId,usage.TimestampUtc,usage),
            Cell.Of("project_registry","test-project","0",new Project("test-project","Example project")));
        var homeSync=new FolderSync(homeDb);
        var peerSync=new FolderSync(peerDb);
        await homeSync.RunAsync(settings with {TelemetrySyncEnabled=false},"fixture",CancellationToken.None);
        Check(!Directory.EnumerateFileSystemEntries(folder).Any(),"sharing disabled by default makes no export");
        await homeSync.RunAsync(settings,"fixture",CancellationToken.None);
        var accountFolder=Path.Combine(folder,"CodexObservatory",settings.AccountBinding!);
        Check(Directory.GetFiles(accountFolder,"*.json").Length==2,"folder export creates per-device latest and month");
        var monthPath=Directory.GetFiles(accountFolder,"*.json").Single(path=>!path.EndsWith("-Latest.json"));
        var monthly=JsonSerializer.Deserialize<MonthDocument>(File.ReadAllText(monthPath),Wire.Json)!;
        Check(monthly.LocalUsageEvents.Length==0 && monthly.Projects.Length==0,"quota-only sharing excludes detailed records by default");
        await homeSync.RunAsync(settings with {ShareUsageDetails=true},"fixture",CancellationToken.None);
        monthly=JsonSerializer.Deserialize<MonthDocument>(File.ReadAllText(monthPath),Wire.Json)!;
        Check(monthly.LocalUsageEvents.Length==1 && monthly.Projects.Length==1,"detailed sharing explicitly includes usage and project data");
        await peerSync.RunAsync(peerSettings,"fixture",CancellationToken.None);
        Check(peerDb.Read<Observation>("quota_snapshots").Length==1,"second device imports account quota");
        await peerSync.RunAsync(peerSettings,"fixture",CancellationToken.None);
        Check(peerDb.Read<Observation>("quota_snapshots").Length==1,"repeated folder import is idempotent");
        var peerSample=sample with {EventId="peer-sample",ObserverNodeId=peer.NodeId};
        peerDb.Commit(Cell.Of("quota_snapshots",peerSample.EventId,peerSample.MeasuredAtUtc,peerSample));
        await peerSync.RunAsync(peerSettings,"fixture",CancellationToken.None);
        await homeSync.RunAsync(settings,"fixture",CancellationToken.None);
        Check(homeDb.Read<Observation>("quota_snapshots").Any(x=>x.ObserverNodeId==peer.NodeId),"two-device reverse folder sync");
        using var otherDb=new TelemetryRepository(Path.Combine(root,"folder-other.sqlite"));
        await new FolderSync(otherDb).RunAsync(settings with {AccountBinding=new string('B',64)},"fixture",CancellationToken.None);
        Check(otherDb.Read<Observation>("quota_snapshots").Length==0,"different accounts isolated");
    }
    
    private static void Check(bool condition,string name)
    {
        if(!condition)throw new InvalidOperationException(name);
        Console.WriteLine("PASS Observatory "+name);
    }
}
