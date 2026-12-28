namespace Highland.Domain;

public static class ReviewClock
{
    private static readonly TimeZoneInfo PracticeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    public static DateTimeOffset DueAt(DateTimeOffset openedAt, bool safety)
    {
        var remaining = TimeSpan.FromHours(safety ? 4 : 8);
        // Count local working hours; Monday can have a different UTC offset from Friday.
        var at = TimeZoneInfo.ConvertTime(openedAt, PracticeZone).DateTime;
        while (true)
        {
            var day = at.Date;
            if (at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && at < day.AddHours(17))
            {
                if (at < day.AddHours(9))
                    at = day.AddHours(9);
                var available = day.AddHours(17) - at;
                if (available >= remaining)
                    return TimeZoneInfo.ConvertTimeToUtc(at + remaining, PracticeZone);
                remaining -= available;
            }
            at = day.AddDays(1);
        }
    }
}
