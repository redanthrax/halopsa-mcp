using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

internal sealed class CachedRead<T> {
    public T Value { get; set; } = default!;
    public DateTimeOffset CachedAt { get; set; }
}

/// <summary>Serializes <see cref="CachedRead{T}"/> exactly as the size check measures it.</summary>
internal sealed class CachedReadSerializerFactory : IHybridCacheSerializerFactory {
    public bool TryCreateSerializer<T>([NotNullWhen(true)] out IHybridCacheSerializer<T>? serializer) {
        if (typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(CachedRead<>)) {
            serializer = new Serializer<T>();
            return true;
        }
        serializer = null;
        return false;
    }

    private sealed class Serializer<T> : IHybridCacheSerializer<T> {
        public T Deserialize(ReadOnlySequence<byte> source) {
            var reader = new Utf8JsonReader(source);
            return JsonSerializer.Deserialize<T>(ref reader)
                ?? throw new JsonException("Cached payload was empty.");
        }

        public void Serialize(T value, IBufferWriter<byte> target) => target.Write(JsonSerializer.SerializeToUtf8Bytes(value));
    }
}
