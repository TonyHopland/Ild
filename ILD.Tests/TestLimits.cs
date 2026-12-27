namespace ILD.Tests;

// Limits only stop what hangs: a slow or small machine must not fail a test for being slow.
internal static class TestLimits
{
    public const int TestMilliseconds = 5 * 60 * 1000;
    public static readonly TimeSpan Test = TimeSpan.FromMilliseconds(TestMilliseconds);
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(1);
}
