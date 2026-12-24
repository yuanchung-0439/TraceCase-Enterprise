using System.Text;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Search;
using TraceCase.Core.Storage;

namespace TraceCase.Api;

/// <summary>Maintenance commands: "migrate", "reindex", "verify-audit" and "admin create LOGIN".</summary>
static class Commands
{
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
