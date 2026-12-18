using System.Net;
using System.Net.Sockets;

namespace RemoteDesk.Core.Validation;

public sealed record EndpointValidationResult(
    bool IsValid,
    string? NormalizedIp,
    int Port,
    bool IsPrivateOrLoopbackLan,
    string? ErrorMessage);

public static class IpAddressValidator
{
    public static EndpointValidationResult ParseAndValidate(string? input, int defaultPort = 49153)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new EndpointValidationResult(false, null, defaultPort, false, "Masukkan alamat IP lokal tujuan (contoh: 192.168.1.11).");
        }

        var trimmed = input.Trim();
        string ipPart = trimmed;
        int port = defaultPort;

        // Support IPv4:Port format (e.g. 192.168.1.11:49153)
        var colonCount = trimmed.Count(c => c == ':');
        if (colonCount == 1)
        {
            var split = trimmed.Split(':');
            ipPart = split[0].Trim();
            if (!int.TryParse(split[1].Trim(), out port) || port is < 1 or > 65535)
            {
                return new EndpointValidationResult(false, null, defaultPort, false, "Port tidak valid. Gunakan angka antara 1 sampai 65535.");
            }
        }
        else if (trimmed.StartsWith('[') && trimmed.Contains("]:"))
        {
            var closingBracket = trimmed.IndexOf(']');
            ipPart = trimmed[1..closingBracket];
            var portText = trimmed[(closingBracket + 2)..];
            if (!int.TryParse(portText, out port) || port is < 1 or > 65535)
            {
                return new EndpointValidationResult(false, null, defaultPort, false, "Port tidak valid. Gunakan angka antara 1 sampai 65535.");
            }
        }

        if (!IPAddress.TryParse(ipPart, out var parsedIp))
        {
            return new EndpointValidationResult(false, null, defaultPort, false, $"Alamat IP '{ipPart}' tidak valid. Contoh format yang benar: 192.168.1.11");
        }

        if (parsedIp.AddressFamily == AddressFamily.InterNetwork)
        {
            // Ensure strict dotted-quad IPv4 (reject shorthand like "192.168.1")
            if (ipPart.Split('.').Length != 4)
            {
                return new EndpointValidationResult(false, null, defaultPort, false, $"Alamat IPv4 '{ipPart}' harus terdiri dari 4 oktet (contoh: 192.168.1.11).");
            }
        }

        var isLan = IsPrivateOrLoopback(parsedIp);
        return new EndpointValidationResult(true, parsedIp.ToString(), port, isLan, null);
    }

    public static bool IsPrivateOrLoopback(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                10 => true,                                            // 10.0.0.0/8
                172 => bytes[1] >= 16 && bytes[1] <= 31,               // 172.16.0.0/12
                192 => bytes[1] == 168,                                // 192.168.0.0/16
                169 => bytes[1] == 254,                                // 169.254.0.0/16 (APIPA)
                _ => false
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
        }

        return false;
    }
}
