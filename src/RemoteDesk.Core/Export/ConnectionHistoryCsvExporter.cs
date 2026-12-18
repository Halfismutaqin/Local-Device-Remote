using System.Globalization;
using System.Text;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Export;

/// <summary>
/// Exports connection history records to RFC-4180 CSV with Excel formula-injection protection.
/// </summary>
public static class ConnectionHistoryCsvExporter
{
    public static string ExportToCsv(IEnumerable<ConnectionRecord> records)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,DeviceName,IpAddress,LocalUser,Direction,StartedAtLocal,EndedAtLocal,DurationSeconds,Status,Notes");

        foreach (var r in records)
        {
            var startLocal = r.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var endLocal = r.EndedAtUtc.HasValue
                ? r.EndedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;
            var durationSec = ((int)Math.Round(r.Duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

            sb.Append(EscapeCsvField(r.Id)).Append(',');
            sb.Append(EscapeCsvField(r.RemoteDeviceName)).Append(',');
            sb.Append(EscapeCsvField(r.RemoteIpAddress)).Append(',');
            sb.Append(EscapeCsvField(r.LocalUser)).Append(',');
            sb.Append(EscapeCsvField(r.Direction.ToString())).Append(',');
            sb.Append(EscapeCsvField(startLocal)).Append(',');
            sb.Append(EscapeCsvField(endLocal)).Append(',');
            sb.Append(durationSec).Append(',');
            sb.Append(EscapeCsvField(r.Status.ToString())).Append(',');
            sb.AppendLine(EscapeCsvField(r.Notes));
        }

        return sb.ToString();
    }

    public static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // Neutralize spreadsheet formula injection (=, +, -, @)
        var sanitized = value;
        if (sanitized[0] is '=' or '+' or '-' or '@')
        {
            sanitized = "'" + sanitized;
        }

        if (sanitized.Contains(',') || sanitized.Contains('"') || sanitized.Contains('\n') || sanitized.Contains('\r'))
        {
            return "\"" + sanitized.Replace("\"", "\"\"") + "\"";
        }

        return sanitized;
    }
}
