using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace TFM.PublicSuffix.Tests
{
    /// <summary>
    /// Several packages in one host each call the registration, so what matters is that they compose.
    /// </summary>
    public class ServiceExtensionsTests
    {
        private static ServiceCollection Services(params (string Key, string Value)[] settings)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(x =>
                    new KeyValuePair<string, string?>($"{PublicSuffixOptions.SectionName}:{x.Key}", x.Value)))
                .Build());
            return services;
        }

        private static PublicSuffixOptions Resolve(IServiceCollection services)
        {
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<IOptions<PublicSuffixOptions>>().Value;
        }

        [Fact]
        public void RegisteringTwiceAddsOneRefresher()
        {
            var services = Services();
            services.AddTFMPublicSuffix();
            services.AddTFMPublicSuffix();

            using var provider = services.BuildServiceProvider();
            Assert.Single(provider.GetServices<IHostedService>().OfType<PublicSuffixRefreshService>());
        }

        [Fact]
        public void AKeyedServiceInTheCollectionIsNoObstacle()
        {
            //Reading ImplementationType on a keyed descriptor throws in .NET 8.0.0, though not in later patches,
            //so on a patched runtime this passes with or without the guard.
            var services = Services();
            services.AddKeyedSingleton<object>("key", new object());

            services.AddTFMPublicSuffix();
            services.AddTFMPublicSuffix();

            using var provider = services.BuildServiceProvider();
            Assert.Single(provider.GetServices<IHostedService>().OfType<PublicSuffixRefreshService>());
        }

        [Fact]
        public void OptionsAreBoundFromConfiguration()
        {
            var services = Services(("RefreshFromNetwork", "false"), ("RefreshInterval", "2.00:00:00"),
                ("SourceUrl", "https://mirror.example/list.dat"));
            services.AddTFMPublicSuffix();

            var options = Resolve(services);

            Assert.False(options.RefreshFromNetwork);
            Assert.Equal(TimeSpan.FromDays(2), options.RefreshInterval);
            Assert.Equal(new Uri("https://mirror.example/list.dat"), options.SourceUrl);
        }

        [Fact]
        public void ALaterRegistrationDoesNotUndoWhatTheHostConfiguredInCode()
        {
            //The host configures, then a package that depends on this one registers it again.
            var services = Services(("MinimumRuleCount", "5"));
            services.AddTFMPublicSuffix(x => x.MinimumRuleCount = 7);
            services.AddTFMPublicSuffix();

            Assert.Equal(7, Resolve(services).MinimumRuleCount);
        }

        [Fact]
        public void EveryConfigureDelegateIsApplied()
        {
            var services = Services();
            services.AddTFMPublicSuffix(x => x.MinimumRuleCount = 7);
            services.AddTFMPublicSuffix(x => x.RefreshFromNetwork = false);

            var options = Resolve(services);
            Assert.Equal(7, options.MinimumRuleCount);
            Assert.False(options.RefreshFromNetwork);
        }
    }
}
