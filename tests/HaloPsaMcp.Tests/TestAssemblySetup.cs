using System.Runtime.CompilerServices;

namespace HaloPsaMcp.Tests;

internal static class TestAssemblySetup {
    [ModuleInitializer]
    internal static void Init() {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HALOPSA_DPKEY_SECRET"))) {
            Environment.SetEnvironmentVariable("HALOPSA_DPKEY_SECRET", "test-key-ring-secret-0123456789abcdef0123");
        }
    }
}
