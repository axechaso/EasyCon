using EasyDevice.Connection;
using EasyDevice.Connection.Pokeldn;

namespace EasyDevice;

public partial class NintendoSwitch
{
    private readonly IConnectionProvider[]? _connectionProviders;
    private readonly HashSet<string> _knownPokeldnPorts = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<SerialProtocol> SerialProtocols(string port)
    {
        SerialProtocol pokeldn = new(PokeldnSerialClient.DefaultBaudRate, (address, _) => CreatePokeldnConnection(address));
        bool preferred = PrefersPokeldn(port);
        if (preferred)
            yield return pokeldn;
        yield return new(115200, CreateConnection);
        yield return new(9600, CreateConnection);
        if (!preferred)
            yield return pokeldn;
    }

    public NintendoSwitch() { }

    public NintendoSwitch(IEnumerable<IConnectionProvider> connectionProviders)
    {
        ArgumentNullException.ThrowIfNull(connectionProviders);
        _connectionProviders = [.. connectionProviders];
    }

    private string _probeEndpoint = "";
    public string? PreferredPokeldnPort { get; set; }

    private bool PrefersPokeldn(string port) => _knownPokeldnPorts.Contains(port)
        || string.Equals(PreferredPokeldnPort, port, StringComparison.OrdinalIgnoreCase);

    /// <summary>默认协议组合；自定义宿主可通过构造函数提供其他串口或桥接协议。</summary>
    protected virtual IEnumerable<IConnectionProvider> GetConnectionProviders() => _connectionProviders ??
    [
        new SerialConnectionProvider(SerialProtocols(_probeEndpoint)),
        new BridgeConnectionProvider(
        [
            endpoint => new PokeldnConnection(endpoint.Address, new PokeldnServiceTransport(endpoint.Host!, endpoint.Port!.Value))
        ])
    ];

    /// <summary>保留原生串口连接的测试接缝。</summary>
    protected virtual IConnection CreateConnection(string connStr, int baudrate) => new TTLSerialClient(connStr, baudrate);

    /// <summary>保留已公开的 pokeldn 串口测试接缝；它不解析桥接或固件专用地址。</summary>
    protected virtual IConnection CreatePokeldnConnection(string connStr) => new PokeldnSerialClient(connStr);
}