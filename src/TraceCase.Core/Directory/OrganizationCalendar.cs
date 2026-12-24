namespace TraceCase.Core.Directory;

/// <summary>Positions start and end by calendar day where the organization is, not by UTC day.</summary>
public sealed class OrganizationCalendar(TimeProvider clock, TimeZoneInfo zone)
{
    public DateTimeOffset Now => clock.GetUtcNow();
    public DateTime Local => TimeZoneInfo.ConvertTime(Now, zone).DateTime;
    public DateOnly Today => DateOnly.FromDateTime(Local);
    public DateTime At(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, zone).DateTime;

    /// <summary>18:00 after this many working days. shortcut: knows weekends but not public holidays, add a calendar when due dates must be exact.</summary>
    public DateTimeOffset Due(int days)
    {
        var day = Today;
        while (days > 0)
            if ((day = day.AddDays(1)).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days--;
        var local = day.ToDateTime(new(18, 0));
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }
}
