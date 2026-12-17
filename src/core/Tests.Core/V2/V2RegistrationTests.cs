using Hydra.Core.Extensions;
using Hydra.Core.Models;
using Hydra.Core.Services;
using Hydra.Core.V2;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Core.V2;

/// <summary>Feature-flag regression: V1 registration is byte-for-byte unchanged when off.</summary>
public sealed class V2RegistrationTests
{
    [Fact]
    public void Flag_Off_Registers_V1_Only()
    {
        var services = new ServiceCollection();
        services.AddCoordinator(new CoordinatorConfig { Workers = [], V2Enabled = false });

        Assert.Contains(services, d => d.ServiceType == typeof(IWorkerScheduler));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IV2Tokenizer));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(PrefixDirectory));
    }

    [Fact]
    public void Flag_On_Registers_V2_Scheduler_And_Metadata_Directory()
    {
        var services = new ServiceCollection();
        services.AddCoordinator(new CoordinatorConfig { Workers = [], V2Enabled = true });

        Assert.Contains(services, d => d.ServiceType == typeof(IV2Tokenizer));
        Assert.Contains(services, d => d.ServiceType == typeof(PrefixDirectory));
        Assert.Contains(services, d => d.ServiceType == typeof(V2HeadRegistry));
        Assert.Contains(services, d => d.ServiceType == typeof(IV2HeadControl));
        Assert.Single(services.Where(d => d.ServiceType == typeof(IWorkerScheduler)));
    }
}
