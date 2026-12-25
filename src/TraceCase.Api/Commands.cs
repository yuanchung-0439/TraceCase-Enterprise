using System.Runtime.InteropServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Import;
using TraceCase.Core.Search;
using TraceCase.Core.Storage;

namespace TraceCase.Api;

/// <summary>Maintenance commands. docs/platform.md and docs/go-live.md say when to use them.</summary>
static class Commands
{
    /// <summary>Anything else starts the server.</summary>
    public static bool Knows(string[] args) => args is ["migrate"] or ["reindex"] or ["verify-audit"] or ["admin", "create", _] or ["import" or "import-check", ..] or ["backup", _] or ["backup", _, "--every", _] or ["restore-objects", _] or ["check-storage"] or ["check-config"];

    public static async Task<int> Run(string[] args, IServiceProvider services)
    {
        services.GetRequiredService<RequestInfo>().Id = "cli";
        if (args is ["migrate"])
        {
            await services.GetRequiredService<TraceDb>().Database.MigrateAsync();
            // Off by default: in production each bucket is created with its own key and policy.
            if (services.GetRequiredService<IConfiguration>().GetValue<bool>("Storage:CreateBuckets"))
                await services.GetRequiredService<ObjectStore>().CreateBuckets();
            return 0;
        }
        if (args is ["reindex"])
        {
            Console.Error.WriteLine($"已排入 {await services.GetRequiredService<SearchService>().Reindex()} 份檔案，引擎會在背景逐一建立搜尋資料。");
            return 0;
        }
        if (args is ["verify-audit"])
        {
            var check = await services.GetRequiredService<AuditChain>().Verify();
            foreach (var problem in check.Problems) Console.Error.WriteLine(problem);
            foreach (var problem in check.Known) Console.Error.WriteLine("（已結案）" + problem);
            Console.Error.WriteLine(check.Ok ? $"稽核紀錄完整，共核對 {check.Position} 筆。" : $"稽核紀錄與鏈結不符，共 {check.Problems.Count} 處。");
            return check.Ok ? 0 : 1;
        }
        if (args is ["import" or "import-check", ..]) return await Move(args, services);
        if (args is ["backup", var folder, ..])
        {
            using var ended = new CancellationTokenSource();
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; ended.Cancel(); });
            return await BackUp(folder, args.Length == 4 ? int.Parse(args[3]) : null, services, ended.Token);
        }
        if (args is ["restore-objects", var from])
            try
            {
                Console.Error.WriteLine($"已放回 {await services.GetRequiredService<Backup>().Restore(from)} 個檔案。");
                return 0;
            }
            catch (Fault fault)
            {
                Console.Error.WriteLine(fault.Message);
                return 1;
            }
        if (args is ["check-config"])
        {
            var golive = ActivatorUtilities.CreateInstance<GoLive>(services);
            var unfit = await golive.Problems();
            foreach (var remark in golive.Remarks()) Console.Error.WriteLine("（建議）" + remark);
            foreach (var problem in unfit) Console.Error.WriteLine("- " + problem);
            Console.Error.WriteLine(unfit.Count == 0 ? "設定可以上線。" : $"有 {unfit.Count} 項設定還不適合存放正式文件。");
            return unfit.Count == 0 ? 0 : 1;
        }
        if (args is ["check-storage"])
        {
            var problems = await services.GetRequiredService<Backup>().Check();
            foreach (var problem in problems) Console.Error.WriteLine(problem);
            Console.Error.WriteLine(problems.Count == 0 ? "每個版本的檔案都在，內容和紀錄相符。" : $"有 {problems.Count} 個檔案不見或內容不符。");
            return problems.Count == 0 ? 0 : 1;
        }
        try
        {
            Console.Error.Write("新管理員的密碼（12 字以上）：");
            var password = ReadSecret();
            Console.Error.WriteLine();
            await services.GetRequiredService<Organization>()
                .CreatePerson(null, new(args[2], args[2], password, Duties: [Duty.PlatformAdmin]));
            Console.Error.WriteLine("已建立平台管理員。");
            return 0;
        }
        catch (Fault fault)
        {
            Console.Error.WriteLine(fault.Message);
            return 1;
        }
        catch (DbUpdateException)
        {
            Console.Error.WriteLine("無法建立：帳號已存在。");
            return 1;
        }
    }

    /// <summary>A failed attempt is written down in the database, and the next one starts at its usual time.</summary>
    static async Task<int> BackUp(string folder, int? minutes, IServiceProvider services, CancellationToken stop)
    {
        while (true)
        {
            var next = Environment.TickCount64 + (minutes ?? 0) * 60_000L;
            var failed = false;
            try
            {
                await using var scope = services.CreateAsyncScope();
                var done = await scope.ServiceProvider.GetRequiredService<Backup>().Run(folder, stop);
                Console.Error.WriteLine($"備份完成 {done.Point}：新增 {done.Copied} 個檔案，移出 {done.Gone} 個，到期刪除 {done.Purged} 個。{done.Problem}");
                failed = done.Problem is not null;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
            catch (Exception e) when (minutes is not null)
            {
                failed = true;
                Console.Error.WriteLine($"備份失敗：{e.Message}");
            }
            if (minutes is null) return failed ? 1 : 0;
            // A new installation has no copy of the database yet. Look again soon, so that the first backup is not late.
            var wait = failed ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(Math.Max(0, next - Environment.TickCount64));
            try { await Task.Delay(wait, stop); }
            catch (OperationCanceledException) { return 0; }
        }
    }

    const string Usage = """
        用法：
          import 資料夾 --digest 清單摘要 --actor 管理員帳號 [--dry-run] [--same-people 帳號,帳號] [--same-departments 代碼,代碼]
          import-check 資料夾 --digest 清單摘要 --report 報告檔
        """;

    static async Task<int> Move(string[] args, IServiceProvider services)
    {
        string? Value(string name) => Array.IndexOf(args, name) is > 0 and var at && at + 1 < args.Length ? args[at + 1] : null;
        string[] Names(string name) => Value(name)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        void Say(string text) => Console.Error.WriteLine(text);
        // Reports hold the names of documents, so their number is limited here and the file has them all.
        void List(string title, IReadOnlyCollection<string> lines)
        {
            if (lines.Count == 0) return;
            Say($"{title}（{lines.Count}）");
            foreach (var line in lines.Take(50)) Say("  " + line);
            if (lines.Count > 50) Say($"  …另外 {lines.Count - 50} 項");
        }
        if (args.Length < 2 || args[1].StartsWith('-') || Value("--digest") is not { } digest || (args[0] == "import" ? Value("--actor") : Value("--report")) is not { } last)
        {
            Say(Usage);
            return 2;
        }
        try
        {
            if (args[0] == "import")
            {
                var dry = args.Contains("--dry-run");
                var done = await services.GetRequiredService<Importer>().Run(args[1], digest, last, dry, Names("--same-people"), Names("--same-departments"), Say);
                List("先處理這些衝突，目前沒有匯入任何東西", done.Conflicts);
                List("沒有匯入的文件", done.Problems);
                if (done.Conflicts.Count == 0) Say($"{(dry ? "試跑完成，沒有寫入。將會匯入" : "已匯入")} {done.People} 個帳號、{done.Documents} 份文件、{done.Events} 筆舊紀錄。");
                return done.Conflicts.Count + done.Problems.Count == 0 ? 0 : 1;
            }
            // Opened first, because the check can take hours.
            await using var report = new StreamWriter(last);
            var check = await services.GetRequiredService<ImportCheck>().Run(args[1], digest, Say);
            await report.WriteAsync(System.Text.Json.JsonSerializer.Serialize(check, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            List("內容不符", check.Problems);
            List("比舊平台多看得到的人", [.. check.Wider.Select(w => $"{w.Login}：「{w.Document}」（舊編號 {w.Old}）")]);
            List("要由擁有者重新分享", [.. check.Lost.Select(l => $"{l.Login}：「{l.Document}」（舊編號 {l.Old}）")]);
            Say(check.Ok ? $"核對通過：{check.Documents} 份文件、{check.Versions} 個版本的內容一致，沒有人多看到任何文件。" : "核對沒有通過，請先不要切換。");
            return check.Ok ? 0 : 1;
        }
        catch (Fault fault)
        {
            Say(fault.Message);
            return 1;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or DirectoryNotFoundException)
        {
            Say($"無法寫入 {last}。請確認資料夾存在，並把擁有者改成 1654。");
            return 1;
        }
    }

    static string ReadSecret()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
            if (key.Key == ConsoleKey.Backspace) text.Length = Math.Max(0, text.Length - 1);
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        return text.ToString();
    }
}
