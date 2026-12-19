using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Azure.Cosmos;

namespace ChanPay.Persistence;

internal sealed class CosmosSystemTextJsonSerializer : CosmosSerializer
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    static CosmosSystemTextJsonSerializer()
    {
        Options.Converters.Add(new JsonStringEnumConverter());
    }

    public override T FromStream<T>(Stream stream)
    {
        if (typeof(Stream).IsAssignableFrom(typeof(T)))
            return (T)(object)stream;

        using (stream)
            return JsonSerializer.Deserialize<T>(stream, Options)
                ?? throw new JsonException($"Cosmos DB returned an empty {typeof(T).Name} document.");
    }

    public override Stream ToStream<T>(T input)
    {
        if (input is Stream stream)
            return stream;

        var result = new MemoryStream();
        JsonSerializer.Serialize(result, input, Options);
        result.Position = 0;
        return result;
    }
}
