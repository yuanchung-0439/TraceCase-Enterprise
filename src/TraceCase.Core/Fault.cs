namespace TraceCase.Core;

/// <summary>A refusal the user can act on. Code is stable English, message is shown as is.</summary>
public sealed class Fault(string code, string message, int status = 409) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

/// <summary>Identifies the current request in the audit log. Background work sets its own id.</summary>
public sealed class RequestInfo
{
    public string Id { get; set; } = "";
}
