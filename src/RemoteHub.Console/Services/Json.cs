using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteHub.Console.Services;

/// <summary>Accepts JSON numbers where we model ids as strings (server id type is not fixed by the contract).</summary>
internal sealed class FlexibleStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            _ => throw new JsonException("문자열로 변환할 수 없는 값입니다."),
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        o.Converters.Add(new FlexibleStringConverter());
        return o;
    }

    /// <summary>Ids are opaque; send numeric-looking ids back as numbers so int/long id columns accept them.</summary>
    public static object IdValue(string id) => long.TryParse(id, out var n) ? n : id;
}
