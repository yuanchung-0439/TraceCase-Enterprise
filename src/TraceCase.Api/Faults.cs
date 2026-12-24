using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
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
            _ => null,
        };
        if (fault is null)
        {
            log.LogError(error, "Unhandled failure in request {Request}", http.TraceIdentifier);
            fault = new Fault("unexpected", $"系統發生未預期的錯誤，請稍後再試，或提供編號 {http.TraceIdentifier} 給管理員。", 500);
        }
        http.Response.StatusCode = fault.Status;
        await http.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = fault.Status,
            Detail = fault.Message,
            Extensions = { ["code"] = fault.Code },
        }, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json", stop);
        return true;
    }
}
