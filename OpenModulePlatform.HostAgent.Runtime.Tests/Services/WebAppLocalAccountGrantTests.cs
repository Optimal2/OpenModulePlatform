using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class WebAppLocalAccountGrantTests
{
    [Theory]
    [InlineData(@".\svc-example")]
    [InlineData("svc-example")]
    public void LocalAccount_IsTriedWithTheMachineNameFirst(string userName)
    {
        var grants = WebAppDeploymentService.PlanChildApplicationDirectoryGrants(
            Path.Join("C:", "omp", "portal"),
            "OpenModulePlatform",
            new HostAgentIisAppPoolIdentitySettings(),
            Path.Join("C:", "omp", "webapps", "example"),
            "OMP_Example",
            new HostAgentIisAppPoolIdentitySettings { UserName = userName },
            Path.Join("C:", "omp", "webapps"));

        Assert.Equal(
            [Environment.MachineName + @"\svc-example", userName, @"IIS AppPool\OMP_Example"],
            grants[1].AccountNames);
    }
}
