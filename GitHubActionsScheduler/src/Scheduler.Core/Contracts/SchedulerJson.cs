using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scheduler.Core.Contracts;

public static class SchedulerJson
{
    public const int SchemaVersion = 1;
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowOutOfOrderMetadataProperties = true,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            Converters = { new SingleNameEnumConverterFactory() }
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class SingleNameEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(SingleNameEnumConverter<>).MakeGenericType(typeToConvert))!;
    }

    // 複数名を合成すると、別の有効な状態になり得るため、変換前に定義名と照合する。
    private sealed class SingleNameEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        private static readonly Dictionary<string, T> Names = Enum.GetNames<T>()
            .ToDictionary(name => name, name => Enum.Parse<T>(name), StringComparer.Ordinal);

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && Names.TryGetValue(reader.GetString()!, out var value))
                return value;

            throw new JsonException($"Expected a single defined {typeof(T).Name} name.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException($"Undefined {typeof(T).Name}."));
    }
}
