using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Api;
using TraceCase.Core.Directory;

namespace TraceCase.Tests;

/// <summary>Starts from settings that are fit for real use, and spoils one at a time.</summary>
public class GoLiveTests(Fixture fixture) : SigningTest(fixture)
{
    readonly Dictionary<string, string> settings = new()
    {
        ["PublicUrl"] = "https://docs.company.test", ["Signing:Notice"] = "", ["Policy:RequireAntivirus"] = "true", ["Backup:Expected"] = "true",
        ["Storage:Zones:L1:AccessKey"] = "a", ["Storage:Zones:L2:AccessKey"] = "b", ["Storage:Zones:L3:AccessKey"] = "c", ["Storage:Zones:L4:AccessKey"] = "d", ["Storage:Zones:L5:AccessKey"] = "e",
        ["Storage:Zones:Q:AccessKey"] = "f", ["Storage:Audit:AccessKey"] = "g",
    };

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
    }

    async Task<IReadOnlyList<string>> Problems()
    {
        await using var scope = Api().Services.CreateAsyncScope();
        return await ActivatorUtilities.CreateInstance<GoLive>(scope.ServiceProvider).Problems();
    }

    async Task Staff(params (string Login, Duty Duties)[] people)
    {
        await Sql("update people set duties = 0"); // The world has somebody with every duty.
        foreach (var (login, duties) in people) await Person(login, duties);
        await Sql("insert into backup_runs (started_at, finished_at) values (now(), now())");
    }

    [Fact]
    public async Task Sound_settings_have_no_problems()
    {
        await Staff(("one", Duty.Security | Duty.Audit), ("two", Duty.Security | Duty.Audit));
        Assert.Empty(await Problems());
    }

    [Theory]
    [InlineData("PublicUrl", "http://docs.company.test", "HTTPS")]
    [InlineData("Signing:Notice", "測試憑證，不具效力", "測試憑證")]
    [InlineData("Policy:RequireAntivirus", "false", "防毒")]
    [InlineData("Backup:Expected", "false", "備份")]
    public async Task Each_unfit_setting_is_named(string key, string value, string word)
    {
        await Staff(("one", Duty.Security | Duty.Audit), ("two", Duty.Security | Duty.Audit));
        settings[key] = value;
        Assert.Contains(word, Assert.Single(await Problems()));
    }

    /// <summary>The storage that comes with the platform has one account, so this alone must not keep anyone from starting.</summary>
    [Fact]
    public async Task One_storage_account_for_everything_is_only_a_remark()
    {
        await Staff(("one", Duty.Security | Duty.Audit), ("two", Duty.Security | Duty.Audit));
        settings["Storage:Zones:L4:AccessKey"] = "a";
        Assert.Empty(await Problems());
        await using var scope = Api().Services.CreateAsyncScope();
        Assert.Contains("儲存帳號", Assert.Single(ActivatorUtilities.CreateInstance<GoLive>(scope.ServiceProvider).Remarks()));
    }

    [Fact]
    public async Task A_company_certificate_that_ends_soon_is_named()
    {
        await Staff(("one", Duty.Security | Duty.Audit), ("two", Duty.Security | Duty.Audit));
        _ = Main.Services; // Makes the certificate.
        Clock.Offset = keys.Current().Certificate.NotAfter - DateTime.Now - TimeSpan.FromDays(59);
        await Sql($"update backup_runs set finished_at = '{Clock.GetUtcNow():O}'");
        Assert.Contains("公司憑證", Assert.Single(await Problems()));
    }

    [Fact]
    public async Task Two_people_are_needed_where_two_must_agree()
    {
        await Staff(("one", Duty.Security | Duty.Audit));
        var problems = await Problems();
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("資安"));
        Assert.Contains(problems, p => p.Contains("稽核"));
        await Sql("update people set duties = 0");
        await Sql("delete from backup_runs");
        Assert.Contains(await Problems(), p => p.Contains("備份"));
    }
}
