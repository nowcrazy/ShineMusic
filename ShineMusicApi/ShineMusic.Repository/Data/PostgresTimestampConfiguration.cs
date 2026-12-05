using SqlSugar;

namespace ShineMusic.Repository.Data;

/// <summary>Fixes PostgreSQL timestamp behavior before any provider or Npgsql type mapping is initialized.</summary>
public static class PostgresTimestampConfiguration
{
    /// <summary>Uses UTC timestamps and preserves the existing disabled infinity-conversion policy.</summary>
    public static void Initialize()
    {
        // Otherwise every SqlSugar provider constructor resets these process-wide switches.
        // Npgsql caches them on first use, so an SQL callback is too late to establish the policy.
        StaticConfig.AppContext_ConvertInfinityDateTime = true;
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
        AppContext.SetSwitch("Npgsql.DisableDateTimeInfinityConversions", true);
    }
}
