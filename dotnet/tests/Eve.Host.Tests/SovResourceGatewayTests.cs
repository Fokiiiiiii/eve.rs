using System.Text.Json;
using Eve.Host.PublicGateway;
using Eve.Sde;

namespace Eve.Host.Tests;

public sealed class SovResourceGatewayTests
{
    private const long Build = 3_720_952;
    private const string Planet = "eve_public.sovereignty.resource.planet.api.";
    private const string Star = "eve_public.sovereignty.resource.star.api.";

    private static readonly IReadOnlyDictionary<string, GatewayHandler> Handlers = new SovResourceGateway(
    [
        Row(40013180, """{"power": 740}"""),
        Row(40013181, """{"power": 0, "workforce": 3490}"""),
        Row(40013231, """{"power": 0, "workforce": 0, "reagent": {"type_id": 81144, "amount_per_cycle": 41, "cycle_period": 3600, "secured_capacity": 59860, "unsecured_capacity": 59860}}"""),
    ], new HashSet<long> { 40013180 }, Build).Handlers();

    [Fact]
    public async Task The_client_reads_every_planet_once_and_is_told_when_nothing_changed()
    {
        var first = await Send(Planet + "GetAllDefinitionsRequest", [0x10, 0x01]);   // no_known_version
        Assert.Equal((200u, Planet + "GetAllDefinitionsResponse"), (first.StatusCode, first.ResponseTypeName));
        var fields = ProtoReader.Fields(first.Payload);
        var planets = fields.Where(field => field.Number == 1).ToArray();
        Assert.Equal([40013181, 40013231], planets.Select(planet => (long)Field(Field(planet.Bytes, 1).Bytes, 1).Scalar));
        Assert.Equal(3490ul, Field(planets[0].Bytes, 3).Scalar);
        var reagent = Field(planets[1].Bytes, 4).Bytes;
        Assert.Equal(81144ul, Field(Field(reagent, 1).Bytes, 1).Scalar);
        Assert.Equal(81144ul, Field(Field(reagent, 3).Bytes, 1).Scalar);
        var definition = Field(reagent, 2).Bytes;
        Assert.Equal([41ul, 50ul, 59860ul, 59860ul], new[] { 1, 3, 4, 5 }.Select(number => Field(definition, number).Scalar));
        Assert.Equal(3600ul, Field(Field(definition, 2).Bytes, 1).Scalar);

        var version = Field(first.Payload, 2).Bytes;
        Assert.Equal((ulong)Build, Field(version, 1).Scalar);
        var known = new ProtoWriter();
        known.Message(1, version.ToArray());
        Assert.Equal(304u, (await Send(Planet + "GetAllDefinitionsRequest", known.ToArray())).StatusCode);
        Assert.Equal(200u, (await Send(Planet + "GetDefinitionsVersionRequest", known.ToArray())).StatusCode);
        Assert.Equal(404u, (await Send(Planet + "GetDefinitionsVersionRequest", [0x0A, 0x02, 0x08, 0x01])).StatusCode);
    }

    [Fact]
    public async Task The_stars_are_told_with_their_power()
    {
        var answer = await Send(Star + "GetAllConfigurationsRequest", []);
        var star = Assert.Single(ProtoReader.Fields(answer.Payload));
        Assert.Equal((40013180ul, 740ul), (Field(Field(star.Bytes, 1).Bytes, 1).Scalar, Field(star.Bytes, 2).Scalar));
    }

    private static Task<GatewayAnswer> Send(string type, byte[] payload) => Handlers[type](new GatewayRequest([], type, payload, null), CancellationToken.None);

    private static ProtoField Field(ReadOnlyMemory<byte> message, int number) => ProtoReader.Fields(message).Single(field => field.Number == number);

    private static SdeRow Row(long key, string json) => new(key, JsonElement.Parse(json));
}
