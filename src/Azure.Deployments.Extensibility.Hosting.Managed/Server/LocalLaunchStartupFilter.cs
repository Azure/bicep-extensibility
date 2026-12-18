// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Azure.Deployments.Extensibility.Hosting.Managed.Server;

internal sealed class LocalLaunchStartupFilter(IConfiguration configuration) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        if (configuration.GetValue<bool>(ExtensionListenAddressSetup.LocalLaunchVariable))
        {
            var identity = app.ApplicationServices.GetRequiredService<LocalLaunchIdentity>();
            // App-defined listeners must not bypass local launch authentication.
            app.Use(async (context, nextMiddleware) =>
            {
                if (!context.Request.IsHttps || context.Connection.ClientCertificate is not { } certificate ||
                    !identity.MatchesClient(certificate))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                await nextMiddleware(context);
            });
        }

        next(app);
    };
}
