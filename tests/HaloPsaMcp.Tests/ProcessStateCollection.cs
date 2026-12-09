using HaloPsaMcp.Modules.Authentication.Services;
using Xunit;

namespace HaloPsaMcp.Tests;

// Tests that change process-wide state (environment variables, TokenStoreRuntime) must not run in parallel.
[CollectionDefinition("ProcessState", DisableParallelization = true)]
public sealed class ProcessStateCollection;

internal static class TokenStoreRuntimeTestReset {
    internal sealed class Scope : IDisposable {
        private readonly bool _previous;

        private Scope(bool disableDefaultFallback) {
            _previous = TokenStoreRuntime.DisableDefaultFallback;
            TokenStoreRuntime.DisableDefaultFallback = disableDefaultFallback;
        }

        internal static Scope WithDefaultFallbackDisabled() => new(true);

        internal static Scope WithDefaultFallbackEnabled() => new(false);

        public void Dispose() {
            TokenStoreRuntime.DisableDefaultFallback = _previous;
        }
    }
}
