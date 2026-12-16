using System;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>
/// Whether the database tests must run. CI's Linux jobs set <c>DBMCP_TEST_REQUIRE_DATABASES=true</c>, so a database
/// variable that is missing or misnamed fails those tests instead of skipping them, and the job can't go green
/// without having run them.
/// </summary>
internal static class DatabaseTests
{
    public const string RequireVariable = "DBMCP_TEST_REQUIRE_DATABASES";

    public static bool Required =>
        string.Equals(Environment.GetEnvironmentVariable(RequireVariable), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws when the database tests must run and <paramref name="variable"/>, which they need, is not set.</summary>
    public static void ThrowIfRequired(string variable)
    {
        if (Required)
        {
            throw new InvalidOperationException(
                $"{RequireVariable} is true, but {variable} is not set, so its database tests can't run. Set it (README, Testing).");
        }
    }
}
