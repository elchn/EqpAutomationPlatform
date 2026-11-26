using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Hosting;
using Eqp.Core.Engine.Services;
using Eqp.Core.Engine.Capibilities.Communications;
using Eqp.Core.Engine.Capibilities.Spooling;
using Eqp.Drivers.Secs4Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eqp.Core.Engine.DependencyInjection;

public static class EqpEngineServiceCollectionExtensions
{
    public static IServiceCollection AddEqpAutomationEngine(
        this IServiceCollection services,
        IConfiguration configuration,
        string spoolDirectory = "SpoolData")
    {
        // 1. 绑定并校验 ECID 热重载配置
        services.AddOptions<GemEcidOptions>()
            .Bind(configuration)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // 2. 注册基础设施与协议驱动
        services.AddSingleton<PriorityCentralMediator>();
        services.AddSingleton<ISecsDriverStack, Secs4NetDriverAdapter>();
        services.AddSingleton(_ => new SpoolingManager(spoolDirectory));

        // 3. 注册核心业务模块 (IModule)
        services.AddSingleton<EcidOptionsService>();
        services.AddSingleton<GemCommunicationModule>();
        //services.AddSingleton<OfficialMsemModule>();
        //services.AddSingleton<TraceabilityAuditModule>();

        // 4. 注册后台宿主服务
        services.AddHostedService<EqpAutomationHostedService>();

        return services;
    }
}
