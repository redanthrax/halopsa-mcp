using System.Runtime.CompilerServices;
using HaloPsaMcp.Modules.Common.Models;
using Microsoft.Extensions.Configuration;

namespace HaloPsaMcp.Tests;

internal static class TestAssemblySetup {
    [ModuleInitializer]
    internal static void Init() {
        AppSettings.UserSecrets = new ConfigurationBuilder().Build();
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HALOPSA_DPKEY_SECRET"))) {
            Environment.SetEnvironmentVariable("HALOPSA_DPKEY_SECRET", "test-key-ring-secret-0123456789abcdef0123");
        }
    }
}
