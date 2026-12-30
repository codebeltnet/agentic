namespace Widget;

public static class Backoff
{
    public static TimeSpan Next(int attempt) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));
}
