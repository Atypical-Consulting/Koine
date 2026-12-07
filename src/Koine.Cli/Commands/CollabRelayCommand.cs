using System.ComponentModel;
using Koine.Cli.Collab;
using Koine.Mcp;
using Spectre.Console.Cli;

namespace Koine.Cli.Commands;

/// <summary>
/// <c>koine collab-relay</c> (issue #1810, ADR 0028): runs the WebSocket relay a Koine Studio browser tab
/// dials to create or join a live co-editing session. Set Studio's <c>collab.relayUrl</c> to the printed
/// <c>ws(s)://…/collab</c> URL. Loopback by default; a network-reachable bind requires <c>--cert</c> so the
/// relay serves <c>wss://</c>, or keep it on loopback behind a TLS-terminating proxy.
/// </summary>
internal sealed class CollabRelayCommand : AsyncCommand<CollabRelayCommand.Settings>
{
    internal sealed class Settings : CommandSettings
    {
        [CommandOption("--host <HOST>")]
        [Description("Bind address (default 127.0.0.1, loopback only). A non-loopback address requires --cert.")]
        public string? Host { get; init; }

        [CommandOption("--port <PORT>")]
        [Description("Port (default 0 = OS-assigned; the bound endpoint is printed to stderr).")]
        public int Port { get; init; }

        [CommandOption("--cert <PFX>")]
        [Description("PKCS#12 certificate to serve wss:// (TLS) directly.")]
        public string? Cert { get; init; }

        [CommandOption("--cert-password <PASSWORD>")]
        [Description("Password for the --cert file, if it has one.")]
        public string? CertPassword { get; init; }

        [CommandOption("--allowed-host <HOST>")]
        [Description("Public host name a TLS-terminating proxy forwards (loopback bind only; repeatable).")]
        public string[] AllowedHosts { get; init; } = [];

        [CommandOption("--allowed-origin <ORIGIN>")]
        [Description("Web origin Studio is served from, e.g. https://studio.example (loopback bind only; repeatable).")]
        public string[] AllowedOrigins { get; init; } = [];
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var host = string.IsNullOrWhiteSpace(settings.Host) ? HttpHost.DefaultHost : settings.Host;
        return CollabRelayHost.RunAsync(
            host, settings.Port, settings.Cert, settings.CertPassword, settings.AllowedHosts, settings.AllowedOrigins);
    }
}
