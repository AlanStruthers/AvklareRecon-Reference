using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace Avklare.Recon.Core.Tests;

public sealed class TargetFrameworkTests
{
    [Fact]
    public void CoreTargetsNet10()
    {
        var assembly = Assembly.Load("Avklare.Recon.Core");
        var targetFramework = assembly.GetCustomAttribute<TargetFrameworkAttribute>();

        Assert.Equal(".NETCoreApp,Version=v10.0", targetFramework?.FrameworkName);
    }
}
