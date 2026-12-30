using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TFM.PublicSuffix;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class ServiceExtensions
    {
        /// <summary>
        /// Registers the background refresh for the Public Suffix List.
        /// </summary>
        /// <remarks>
        /// Lookups through <see cref="PublicSuffixList.GetCookieDomain"/> work without this: the embedded list
        /// is loaded on first use and needs nothing registered. All this adds is the hosted service that
        /// replaces that list with a current one, so an app that never calls it simply keeps the copy the
        /// package shipped with.
        /// <para>
        /// Idempotent, because every TFM tracking package calls it and a host may call it as well.
        /// </para>
        /// </remarks>
        /// <param name="services">The service collection to add the refresh to.</param>
        /// <param name="configure">
        /// Applied after the <c>TFM:PublicSuffix</c> configuration section, and additively, so a host and a
        /// provider package can each set what they care about without either overwriting the other.
        /// </param>
        public static IServiceCollection AddTFMPublicSuffix(this IServiceCollection services,
            Action<PublicSuffixOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            //Checked on the implementation and not the service type, unlike the rest of the family: every
            //AddHostedService in the app registers under IHostedService, so a ServiceType check here would
            //see somebody else's hosted service and skip registering this one. Keyed services are excluded
            //first because reading ImplementationType on one throws in the first .NET 8 releases.
            if (!services.Any(x => !x.IsKeyedService && x.ImplementationType == typeof(PublicSuffixRefreshService)))
            {
                //Bound once only. A later call would bind again after the host's own configure delegate, and
                //so quietly undo it.
                services.AddOptions<PublicSuffixOptions>().BindConfiguration(PublicSuffixOptions.SectionName);
                services.AddHttpClient(PublicSuffixRefreshService.HttpClientName);
                services.AddHostedService<PublicSuffixRefreshService>();
            }

            if (configure != null)
                services.Configure(configure);

            return services;
        }
    }
}
