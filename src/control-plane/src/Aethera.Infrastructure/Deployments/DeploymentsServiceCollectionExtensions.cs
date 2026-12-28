using Aethera.Infrastructure.Crypto;
using Aethera.Engine.Deployments;
using Aethera.Engine.Proxy;
using Aethera.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aethera.Infrastructure.Deployments;

public static class DeploymentsServiceCollectionExtensions
{
    /// <summary>Registers the deployment strategies, the proxy provider, the deploy and lifecycle job handlers and <see cref="DeploymentService"/>.</summary>
    public static IServiceCollection AddAetheraDeployments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ProxyOptions>().Bind(configuration.GetSection(ProxyOptions.SectionName))
            .PostConfigure<IServiceProvider>((options, sp) => options.TrustToken = sp.GetService<MasterKeyring>() is { } keyring ? ProxyTrust.Token(keyring) : null);
        services.TryAddSingleton<IProxyProvider, TraefikProxyProvider>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDeploymentStrategy, RecreateStrategy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDeploymentStrategy, LowDowntimeStrategy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDeploymentStrategy, ComposeStrategy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, DeployJobHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, LifecycleJobHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TeardownJobHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, Handover.HandoverJobHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, Handover.PortTakeoverJobHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, Handover.CoolifyRemovalJobHandler>());
        services.TryAddSingleton(Handover.HandoverTiming.Default);
        services.TryAddScoped<DeploymentService>();
        services.TryAddSingleton(sp => new GitHub.GitHubAppClient(
            new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(15) },
            sp.GetRequiredService<Aethera.Domain.IClock>()));
        services.TryAddSingleton<BuildSlotGate>(); // the per-server cap on parallel builds (ADR 0004)
        services.TryAddSingleton<ProxyAutoEnsurer>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Agents.Sessions.IAgentConnectedHook, ProxyAutoEnsurer>(sp => sp.GetRequiredService<ProxyAutoEnsurer>()));
        return services;
    }
}
