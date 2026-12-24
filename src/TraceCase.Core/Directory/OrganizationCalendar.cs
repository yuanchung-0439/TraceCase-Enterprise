namespace TraceCase.Core.Directory;

/// <summary>Positions start and end by calendar day where the organization is, not by UTC day.</summary>
public sealed class OrganizationCalendar(TimeProvider clock, TimeZoneInfo zone)
{
    public DateTimeOffset Now => clock.GetUtcNow();
    public DateTime Local => TimeZoneInfo.ConvertTime(Now, zone).DateTime;
    public DateOnly Today => DateOnly.FromDateTime(Local);
}
