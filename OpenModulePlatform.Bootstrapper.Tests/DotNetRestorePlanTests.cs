using System.Xml.Linq;

namespace OpenModulePlatform.Bootstrapper.Tests;

public class DotNetRestorePlanTests
{
    private static string[] Publish(string project) =>
        ["publish", project, "-c", "Release", "-o", "out", "-p:Deterministic=true",
            "-p:ContinuousIntegrationBuild=true", "-p:PathMap=root=/_/repo"];

    [Fact]
    public void RestoresDistinctProjectsOncePerRepositoryAndOnlySkipsForCoveredProjects()
    {
        var calls = new List<string>();
        var plan = new DotNetRestorePlan((root, _) =>
            [root + "/a.csproj", root + "/b.csproj", null, root + "/a.csproj"], _ => { });
        void Restore(string root, string[] args)
        {
            calls.Add(root);
            Assert.Equal("restore", args[0]);
            var projects = XDocument.Load(args[1]).Descendants("RestoreGraphProjectInputItems")
                .Select(item => item.Attribute("Include")!.Value).ToArray();
            Assert.Equal([root + "/a.csproj", root + "/b.csproj"], projects);
            Assert.Contains("-p:Configuration=Release", args);
            Assert.Contains("-p:_IsPublishing=true", args);
            Assert.Contains("--disable-build-servers", args);
            Assert.DoesNotContain("-o", args);
            Assert.All(Publish("").Skip(6), property => Assert.Contains(property, args));
        }

        foreach (var root in new[] { "one", "two" })
        {
            foreach (var file in new[] { "a", "b" })
            {
                var publish = Publish($"{root}/{file}.csproj");
                Assert.Equal([.. publish, "--disable-build-servers", "--no-restore"],
                    plan.PreparePublish(root, root, publish, true, Restore));
            }
            var other = Publish($"{root}/other.csproj");
            Assert.Equal([.. other, "--disable-build-servers"],
                plan.PreparePublish(root, root, other, true, Restore));
        }
        Assert.Equal(["one", "two"], calls);
    }

    [Fact]
    public void FailedRestoreFallsBackForWholeRepository()
    {
        var calls = 0;
        var plan = new DotNetRestorePlan((_, _) => ["a.csproj", "b.csproj"], _ => { });
        foreach (var file in new[] { "a.csproj", "b.csproj" })
        {
            var publish = Publish(file);
            var result = plan.PreparePublish("root", "repo", publish, false, (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("restore failed");
            });
            Assert.Equal(publish, result);
        }
        Assert.Equal(1, calls);
    }
}
