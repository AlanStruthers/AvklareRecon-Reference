using System.Text.Json;
using Avklare.Recon.Web.Portfolio;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class ManagedWalletGeneratorTests
{
    [Fact]
    public async Task ManagedGeneratorRejectsMismatchedIdentityWithoutEchoingHelperOutput()
    {
        var project = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(project.FullName, "AvklareRecon.slnx")))
            project = project.Parent ?? throw new InvalidOperationException("Managed wallet fixture project not found.");
        var helpers = Path.Combine(project.FullName, "tools", "managed-wallet");
        var node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        var realGenerator = new Uri(Path.Combine(helpers, "generate.mjs")).AbsoluteUri;
        var script = Path.Combine(Path.GetTempPath(), $"avklare-wallet-mismatch-{Guid.NewGuid():N}.mjs");
        try
        {
            // Generate a fresh test secret and replace only the public address carried on stdout.
            await File.WriteAllTextAsync(script, $$"""
                const write = process.stdout.write.bind(process.stdout);
                process.stdout.write = (output) => {
                    const [, seed] = output.split('\n');
                    process.stderr.write(seed);
                    return write('rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh\n' + seed + '\n');
                };
                await import({{JsonSerializer.Serialize(realGenerator)}});
                """);
            var generator = new NodeManagedWalletGenerator(node, script,
                Path.Combine(helpers, NodeManagedWalletGenerator.VerifierFileName));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => generator.GenerateAsync(default));
            Assert.Equal("Generated wallet identity is inconsistent.", error.Message);
            Assert.DoesNotContain("sEd", error.ToString());
        }
        finally
        {
            File.Delete(script);
        }
    }
}
