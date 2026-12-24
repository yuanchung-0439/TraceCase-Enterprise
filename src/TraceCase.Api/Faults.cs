using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TraceCase.Core;

namespace TraceCase.Api;

/// <summary>Known refusals keep their message. Anything else is logged and reported without detail.</summary>
sealed class FaultHandler(ILogger<FaultHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception error, CancellationToken stop)
    {
        var fault = error switch
        {
            Fault f => f,
            BadHttpRequestException b => new Fault("bad_request", "請求格式或欄位內容不符，請檢查後再試。", b.StatusCode),
            DbUpdateConcurrencyException => new Fault("stale", "資料已被其他人更新，請重新整理後再修改。", 412),
            DbUpdateException { InnerException: PostgresException { ConstraintName: "ux_documents_name" } } =>
                new Fault("name_exists", "這個位置已有同名文件，請改用其他名稱或位置。"),
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } =>
                new Fault("duplicate", "已有相同的帳號、代碼或名稱，請改用其他名稱。"),
            _ => null,
        };
        if (fault is null)
        {
            log.LogError(error, "Unhandled failure in request {Request}", http.TraceIdentifier);
            fault = new Fault("unexpected", $"系統發生未預期的錯誤，請稍後再試，或提供編號 {http.TraceIdentifier} 給管理員。", 500);
        }
        await Write(http, fault, stop);
        return true;
    }

    public static Task Write(HttpContext http, Fault fault, CancellationToken stop = default)
    {
        http.Response.StatusCode = fault.Status;
        var problem = new ProblemDetails { Status = fault.Status, Detail = fault.Message, Extensions = { ["code"] = fault.Code } };
        foreach (System.Collections.DictionaryEntry extra in fault.Data)
            if (extra.Value is not null) problem.Extensions[(string)extra.Key] = extra.Value;
        return http.Response.WriteAsJsonAsync(problem, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json", stop);
    }
}
