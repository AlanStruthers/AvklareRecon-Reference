using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace Avklare.Recon.Application.Tests;

public sealed class TargetFrameworkTests
{
    [Fact]
    public void ApplicationTargetsNet10()
    {
        var assembly = Assembly.Load("Avklare.Recon.Application");
        var targetFramework = assembly.GetCustomAttribute<TargetFrameworkAttribute>();

        Assert.Equal(".NETCoreApp,Version=v10.0", targetFramework?.FrameworkName);
    }
}
