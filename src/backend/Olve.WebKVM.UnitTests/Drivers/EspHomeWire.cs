namespace Olve.WebKVM.UnitTests.Drivers;

/// <summary>
/// Event streams as the switches' firmware sends them: ESPHome 2026.11.2, <c>web_server</c> version 3 on ESP-IDF
/// (<c>web_server_idf</c>), with the entities of <c>~/esphome/desk-kvm/common/*.yaml</c>. Lines end in CRLF; a ping
/// and a log line carry <c>id:</c> (the XIAO's millis), the first ping <c>retry:</c>; a state event carries neither.
/// On connect the server sends the config ping, then every entity's state with its details, one per event; after
/// that, the state of each change and an uptime ping every 10 s. Trimmed to a few entities each.
/// </summary>
internal static class EspHomeWire
{
    public static string Ping(string json, long millis) => $"retry: 30000\r\nid: {millis}\r\nevent: ping\r\ndata: {json}\r\n\r\n";

    public static string Uptime(long seconds) => $"retry: 30000\r\nid: {seconds * 1000}\r\nevent: ping\r\ndata: {{\"uptime\":{seconds}}}\r\n\r\n";

    public static string State(string json) => $"event: state\r\ndata: {json}\r\n\r\n";

    /// <summary>A log line as the logger writes it: ANSI colour, <c>[level][tag:line]: </c>, the text, the reset.</summary>
    public static string Log(char level, string tag, int line, string text, long millis) =>
        $"id: {millis}\r\nevent: log\r\ndata: \u001b[0;3{Colour(level)}m[{level}][{tag}:{line:000}]: {text}\u001b[0m\r\n\r\n";

    public static string ActiveInput(string state) =>
        State($$"""{"id":"text_sensor/Active input","value":"{{state}}","state":"{{state}}"}""");

    public static string KvmLog(string chunk) =>
        State($$"""{"id":"text_sensor/KVM log","value":"{{chunk}}","state":"{{chunk}}"}""");

    /// <summary>kvm-poc on connect: the switch, JP1 state and serial log packages, the KVM on input 4.</summary>
    public static readonly string KvmPocConnect =
        Ping("""{"title":"KVM PoC","comment":"","ota":true,"log":true,"lang":"en","uptime":4213}""", 4213021)
        + State("""{"id":"button/Input 1","domain":"button","name":"Input 1","entity_category":0}""")
        + State("""{"id":"binary_sensor/Switching","domain":"binary_sensor","name":"Switching","entity_category":0,"value":false,"state":"OFF"}""")
        + State("""{"id":"text_sensor/Active input","domain":"text_sensor","name":"Active input","icon":"mdi:video-input-hdmi","entity_category":0,"value":"4","state":"4"}""")
        + State("""{"id":"text_sensor/JP1 raw","domain":"text_sensor","name":"JP1 raw","entity_category":2,"value":"GPIO1=1 GPIO2=1 SW=1 -> 4","state":"GPIO1=1 GPIO2=1 SW=1 -> 4"}""")
        + State("""{"id":"text_sensor/KVM log","domain":"text_sensor","name":"KVM log","icon":"mdi:text-long","entity_category":0,"value":"[kvm-poc 3fa2.17] Routing Change Port0=>TxA","state":"[kvm-poc 3fa2.17] Routing Change Port0=>TxA"}""")
        + State("""{"id":"sensor/WiFi signal","domain":"sensor","name":"WiFi signal","entity_category":0,"value":-61,"state":"-61 dBm","uom":"dBm"}""");

    /// <summary>desk-kvm on connect: the switch package only, so no "Active input"; its "Input" is the last press.</summary>
    public static readonly string DeskKvmConnect =
        Ping("""{"title":"Desk KVM","comment":"","ota":true,"log":true,"lang":"en","uptime":91}""", 91004)
        + State("""{"id":"button/Input 1","domain":"button","name":"Input 1","entity_category":0}""")
        + State("""{"id":"button/Input 2","domain":"button","name":"Input 2","entity_category":0}""")
        + State("""{"id":"select/Input","domain":"select","name":"Input","entity_category":0,"value":"2","state":"2","option":["1","2","3","4"]}""")
        + State("""{"id":"sensor/Uptime","domain":"sensor","name":"Uptime","entity_category":0,"value":91,"state":"91 s","uom":"s"}""");

    private static char Colour(char level) => level switch
    {
        'E' => '1',
        'W' => '3',
        'I' => '2',
        'C' => '5',
        'D' => '6',
        _ => '7',
    };
}
