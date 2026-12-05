using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using ShineMusic.Repository.Data;

namespace ShineMusic.Tests.Infrastructure;

internal static class TestDatabaseRuntime
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The ModuleInitializer attribute should not be used in libraries",
        Justification = "Test providers run concurrently; process-wide Npgsql policy must be fixed before any test starts.")]
    internal static void Initialize() => PostgresTimestampConfiguration.Initialize();
}
