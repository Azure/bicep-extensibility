// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Net;

namespace Azure.Deployments.Extensibility.Hosting.Managed.Server;

internal sealed class ExtensionListenAddressSetup : IConfigureOptions<KestrelServerOptions>
{
    internal const string PortVariable = "EXTENSION_PORT";
    internal const string HostVariable = "EXTENSION_HOST";
    internal const string LocalLaunchVariable = "BICEP_EXTENSION_LOCAL";

    private readonly IConfiguration configuration;
    private readonly IServiceProvider services;

    public ExtensionListenAddressSetup(IConfiguration configuration, IServiceProvider services)
    {
        this.configuration = configuration;
        this.services = services;
    }

    public void Configure(KestrelServerOptions options)
    {
        var port = this.configuration[PortVariable];
        var host = this.configuration[HostVariable];
        var localLaunch = this.configuration.GetValue<bool>(LocalLaunchVariable);

        if (port is null)
        {
            if (localLaunch)
            {
                throw new InvalidOperationException($"{PortVariable} is required for local launch.");
            }

            if (host is not null)
            {
                throw new InvalidOperationException(
                    $"{HostVariable} is set to '{host}', but {PortVariable} is not set.");
            }

            return;
        }

        var address = ParseHost(host);
        var listenPort = ParsePort(port);
        if (localLaunch)
        {
            if (!IPAddress.IsLoopback(address))
            {
                throw new InvalidOperationException($"{HostVariable} must be a loopback address for local launch.");
            }

            var identity = this.services.GetRequiredService<LocalLaunchIdentity>();
            // This setup runs before Kestrel's default options registration.
            options.ApplicationServices = this.services;
            options.Listen(address, listenPort, endpoint => endpoint.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = identity.Server,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                ClientCertificateValidation = (certificate, _, _) => identity.MatchesClient(certificate),
            }));
            return;
        }

        // A code-configured endpoint overrides ASPNETCORE_URLS and other server addresses unless PreferHostingUrls is set.
        options.Listen(address, listenPort);
    }

    private static int ParsePort(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= IPEndPoint.MaxPort
            ? port
            : throw new InvalidOperationException(
                $"{PortVariable} must be an integer from 1 to {IPEndPoint.MaxPort}, but was '{value}'.");

    private static IPAddress ParseHost(string? value)
    {
        if (value is null)
        {
            return IPAddress.Loopback;
        }

        return IPAddress.TryParse(value, out var address)
            ? address
            : throw new InvalidOperationException($"{HostVariable} must be an IP address, but was '{value}'.");
    }
}
