namespace RemoteDesk.Installer;

public sealed record FirewallRuleSpec(
    string DisplayName,
    string Protocol,
    int LocalPort,
    string NetshArguments);

public static class FirewallCommandBuilder
{
    public const int DefaultDiscoveryPort = 49152;
    public const int DefaultControlPort = 49153;

    public const string DiscoveryRuleName = "LDR (Local Device Remote) - UDP Discovery";
    public const string ControlRuleName = "LDR (Local Device Remote) - TCP Remote Control";

    /// <summary>
    /// Builds Windows Defender Firewall commands strictly scoped to Domain and Private LAN profiles.
    /// Public networks are never permitted.
    /// </summary>
    public static IReadOnlyList<FirewallRuleSpec> BuildAddRuleSpecs(
        string programExePath,
        int discoveryPort = DefaultDiscoveryPort,
        int controlPort = DefaultControlPort)
    {
        if (string.IsNullOrWhiteSpace(programExePath))
        {
            throw new ArgumentException("Program executable path is required.", nameof(programExePath));
        }

        if (discoveryPort is < 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(discoveryPort));
        }

        if (controlPort is < 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(controlPort));
        }

        var safePath = programExePath.Replace("\"", string.Empty);

        return new[]
        {
            new FirewallRuleSpec(
                DiscoveryRuleName,
                "UDP",
                discoveryPort,
                $"advfirewall firewall add rule name=\"{DiscoveryRuleName}\" dir=in action=allow program=\"{safePath}\" protocol=UDP localport={discoveryPort} profile=domain,private enable=yes"),
            new FirewallRuleSpec(
                ControlRuleName,
                "TCP",
                controlPort,
                $"advfirewall firewall add rule name=\"{ControlRuleName}\" dir=in action=allow program=\"{safePath}\" protocol=TCP localport={controlPort} profile=domain,private enable=yes")
        };
    }

    public static IReadOnlyList<string> BuildDeleteRuleArguments()
    {
        return new[]
        {
            $"advfirewall firewall delete rule name=\"{DiscoveryRuleName}\"",
            $"advfirewall firewall delete rule name=\"{ControlRuleName}\""
        };
    }
}
