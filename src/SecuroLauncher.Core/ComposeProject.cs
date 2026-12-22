using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SecuroLauncher.Core;

internal sealed record ComposeProject(LauncherSettings Settings, string Name, string[] Services,
    Uri? Url, string? Override)
{
    public static ComposeProject Read(LauncherSettings settings, string json, bool forStartup)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var name = root.GetProperty("name").GetString() ?? throw new JsonException();
        var services = root.GetProperty("services").EnumerateObject().ToArray();
        if (!services.Any(service => service.Name == "frontend") ||
            !services.Any(service => service.Name == "backend"))
            throw new LauncherException("Select a Securo production Compose file containing frontend and backend services.");

        var names = services.Select(service => service.Name).ToArray();
        if (!forStartup)
            return new ComposeProject(settings, name, names, null, null);

        if (root.TryGetProperty("networks", out var networks) &&
            networks.EnumerateObject().Any(network => network.Value.TryGetProperty("external", out var external) &&
                external.ValueKind == JsonValueKind.True))
            throw new LauncherException("Remove external proxy networks from the local Securo Compose configuration.");

        var yaml = new StringBuilder("services:\n");
        int? frontendPort = null;
        foreach (var service in services)
        {
            var definition = service.Value;
            if (definition.TryGetProperty("network_mode", out var mode) && mode.GetString() == "host")
                throw new LauncherException("Host networking is incompatible with local-only Securo.");
            if (definition.TryGetProperty("labels", out var labels) &&
                labels.TryGetProperty("traefik.enable", out var enabled) &&
                !string.Equals(enabled.GetString(), "false", StringComparison.OrdinalIgnoreCase))
                throw new LauncherException("Disable Traefik routing for the localhost deployment in Securo's .env file.");
            if (!definition.TryGetProperty("ports", out var ports) || ports.GetArrayLength() == 0)
                continue;

            yaml.Append("  ").Append(JsonSerializer.Serialize(service.Name)).AppendLine(":");
            yaml.AppendLine("    ports: !override");
            foreach (var port in ports.EnumerateArray())
            {
                var published = port.GetProperty("published");
                var portText = published.ValueKind == JsonValueKind.String ? published.GetString() : published.GetRawText();
                if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var hostPort) ||
                    hostPort is < 1 or > 65535)
                    throw new LauncherException("Use fixed published ports between 1 and 65535 in the Securo Compose file.");
                var target = port.GetProperty("target").GetInt32();
                var protocol = port.TryGetProperty("protocol", out var transport) ? transport.GetString() : "tcp";
                if (protocol is not ("tcp" or "udp"))
                    throw new LauncherException("Use TCP or UDP port mappings in the Securo Compose file.");

                if (service.Name == "frontend" && protocol == "tcp")
                {
                    if (frontendPort is not null)
                        throw new LauncherException("Publish a single frontend TCP port so the launcher can identify Securo.");
                    frontendPort = hostPort;
                }

                yaml.AppendLine(FormattableString.Invariant($"      - \"127.0.0.1:{hostPort}:{target}/{protocol}\""));
            }
        }

        if (frontendPort is null)
            throw new LauncherException("Publish the frontend port in the production Compose file.");
        var url = new Uri(settings.ApplicationUrl.Length == 0 ? $"http://localhost:{frontendPort}" : settings.ApplicationUrl);
        if (url.Port != frontendPort)
            throw new LauncherException("The application URL must use the published frontend port. Set FRONTEND_PORT and FRONTEND_URL in Securo's .env file.");

        return new ComposeProject(settings, name, names, url, yaml.ToString());
    }
}
