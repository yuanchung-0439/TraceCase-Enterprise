namespace TraceCase.Core.Directory;

/// <summary>Positions start and end by calendar day where the organization is, not by UTC day.</summary>
public sealed class OrganizationCalendar(TimeProvider clock, TimeZoneInfo zone)
{
    /// <summary>The name PostgreSQL knows it by.</summary>
    public string Zone => zone.Id;
    public DateTimeOffset Now => clock.GetUtcNow();
    public DateTime Local => TimeZoneInfo.ConvertTime(Now, zone).DateTime;
    public DateOnly Today => DateOnly.FromDateTime(Local);
    public DateTime At(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, zone).DateTime;

    /// <summary>18:00 after this many working days. shortcut: knows weekends but not public holidays, add a calendar when due dates must be exact.</summary>
    public DateTimeOffset Due(int days, DateTimeOffset? from = null)
    {
        var day = DateOnly.FromDateTime(At(from ?? Now));
        while (days > 0)
            if ((day = day.AddDays(1)).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days--;
        return Utc(day.ToDateTime(new(18, 0)));
    }

    /// <summary>The most recent moment the clock here showed this time.</summary>
    public DateTimeOffset Last(TimeOnly time)
    {
        var today = Utc(Today.ToDateTime(time));
        return today <= Now ? today : Utc(Today.AddDays(-1).ToDateTime(time));
    }

    /// <summary>The moment this day is over here.</summary>
    public DateTimeOffset EndOf(DateOnly day) => Utc(day.AddDays(1).ToDateTime(TimeOnly.MinValue));

    DateTimeOffset Utc(DateTime local) => new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
}
