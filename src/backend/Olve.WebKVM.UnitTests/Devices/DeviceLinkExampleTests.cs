using System.Text.Json;
using System.Text.Json.Serialization;
using Olve.WebKVM.DeviceLink;

namespace Olve.WebKVM.UnitTests.Devices;

/// <summary>
/// The device contract's golden examples (<c>src/spec/device/examples/</c>), which the firmware's tests read too: each
/// fits the contract's JSON Schema, reads strictly as its variant (no unknown member, no member missing, no null the
/// contract doesn't allow) and writes back to the same JSON; every variant has one.
/// </summary>
public sealed class DeviceLinkExampleTests
{
    private static readonly string Examples = Path.Combine(AppContext.BaseDirectory, "device-examples");

    private static readonly JsonSchemaCheck Schema = new(Read("device-link.json"));

    private static readonly DeviceLinkJsonContext Strict = new(new JsonSerializerOptions(DeviceLinkJsonContext.Default.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    });

    [Test]
    [Arguments("hello")]
    [Arguments("state")]
    [Arguments("pressed")]
    [Arguments("ack")]
    [Arguments("serial")]
    [Arguments("log")]
    [Arguments("health")]
    [Arguments("firmware-progress")]
    [Arguments("setup-key")]
    public async Task DeviceExample_FitsTheSchema_ReadsAsItsVariant_AndWritesBackTheSameJson(string type)
    {
        var json = Read($"device/{type}.json");

        var message = json.Deserialize(Strict.DeviceMessage)!;
        var written = JsonSerializer.SerializeToElement(message, DeviceLinkJsonContext.Default.DeviceMessage);

        await Assert.That(Schema.Check("DeviceMessage.json", json)).IsEmpty();
        await Assert.That(written.GetProperty("type").GetString()).IsEqualTo(type);
        await Assert.That(JsonElement.DeepEquals(json, written)).IsTrue();
    }

    [Test]
    [Arguments("welcome")]
    [Arguments("press")]
    [Arguments("replay-serial")]
    [Arguments("firmware")]
    [Arguments("reset")]
    [Arguments("restart")]
    [Arguments("setup-commit")]
    [Arguments("setup-reveal")]
    [Arguments("credential")]
    public async Task ServiceExample_FitsTheSchema_ReadsAsItsVariant_AndWritesBackTheSameJson(string type)
    {
        var json = Read($"service/{type}.json");

        var message = json.Deserialize(Strict.ServiceMessage)!;
        var written = JsonSerializer.SerializeToElement(message, DeviceLinkJsonContext.Default.ServiceMessage);

        await Assert.That(Schema.Check("ServiceMessage.json", json)).IsEmpty();
        await Assert.That(written.GetProperty("type").GetString()).IsEqualTo(type);
        await Assert.That(JsonElement.DeepEquals(json, written)).IsTrue();
    }

    [Test]
    public async Task EveryVariant_HasAnExample_AndEveryExampleAVariant()
    {
        await Assert.That(Files("device")).IsEquivalentTo(Types(DeviceLinkJsonContext.Default.DeviceMessage.PolymorphismOptions!));
        await Assert.That(Files("service")).IsEquivalentTo(Types(DeviceLinkJsonContext.Default.ServiceMessage.PolymorphismOptions!));
    }

    [Test]
    public async Task AnExample_WithAnUnknownMember_DoesNotFit()
    {
        var json = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["type"] = "press", ["id"] = 1, ["input"] = 2, ["extra"] = true });

        await Assert.That(() => json.Deserialize(Strict.ServiceMessage)).Throws<JsonException>();
    }

    [Test]
    public async Task AnExample_OutsideTheSchema_IsCaught()
    {
        var json = JsonDocument.Parse("""{"type":"press","id":1,"input":5}""").RootElement;

        await Assert.That(Schema.Check("ServiceMessage.json", json)).IsNotEmpty();
    }

    private static JsonElement Read(string path) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Examples, path))).RootElement;

    private static IEnumerable<string> Files(string side) =>
        Directory.GetFiles(Path.Combine(Examples, side), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal);

    private static IEnumerable<string> Types(System.Text.Json.Serialization.Metadata.JsonPolymorphismOptions options) =>
        options.DerivedTypes.Select(t => (string)t.TypeDiscriminator!).Order(StringComparer.Ordinal);
}
