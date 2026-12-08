using HaloPsaMcp.Modules.HaloPsa.Middleware;
using JasperFx.CodeGeneration;
using Wolverine;

namespace HaloPsaMcp.Modules;

internal static class WolverineConfiguration {
    public static void Configure(WolverineOptions opts) {
        opts.ApplicationAssembly = typeof(WolverineConfiguration).Assembly;
        opts.Discovery.IncludeAssembly(typeof(WolverineConfiguration).Assembly);
        opts.Policies.AddMiddleware(typeof(ToolAuditMiddleware), chain =>
            chain.MessageType.Namespace?.StartsWith("HaloPsaMcp.Modules.HaloPsa", StringComparison.Ordinal) == true);
        // Handler code is pre-generated into Internal/Generated; regenerate with scripts/wolverine-codegen.sh.
        opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
    }
}
