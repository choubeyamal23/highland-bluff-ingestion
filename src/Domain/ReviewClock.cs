namespace Highland.Domain;

public static class ReviewClock
{
    // Assumed business calendar: 09:00-17:00 UTC, Monday-Friday, no holiday exclusions.
    public static DateTimeOffset DueAt(DateTimeOffset openedAt, bool safety)
    {
        var remaining = TimeSpan.FromHours(safety ? 4 : 8);
        var at = openedAt.ToUniversalTime();
        while (true)
        {
            var day = new DateTimeOffset(at.Date, TimeSpan.Zero);
            if (at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && at < day.AddHours(17))
            {
                if (at < day.AddHours(9))
                    at = day.AddHours(9);
                var available = day.AddHours(17) - at;
                if (available >= remaining)
                    return at + remaining;
                remaining -= available;
            }
            at = day.AddDays(1);
        }
    }
}
