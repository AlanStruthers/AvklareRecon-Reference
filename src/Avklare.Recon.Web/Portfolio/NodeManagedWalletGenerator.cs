using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avklare.Recon.Application;
using Avklare.Recon.Sources.Xrpl;

namespace Avklare.Recon.Web.Portfolio;

internal sealed class NodeManagedWalletGenerator(string executable, string script, string? verifierScript = null) : IManagedWalletGenerator
{
    internal const string VerifierFileName = "verify-address.mjs";

    public async Task<(string Address, byte[] Seed)> GenerateAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var generated = new byte[128];
        var verified = new byte[36];
        try
        {
            var count = await RunAsync(script, ReadOnlyMemory<byte>.Empty, generated, deadline.Token);
            var separator = Array.IndexOf(generated, (byte)'\n', 0, count);
            if (separator is < 25 or > 35 || count - separator - 2 is < 16 or > 64 || generated[count - 1] != '\n')
                throw new InvalidDataException("Invalid wallet generator output.");

            var seed = generated.AsMemory(separator + 1, count - separator - 2);
            var verifier = verifierScript ?? Path.Combine(Path.GetDirectoryName(script)!, VerifierFileName);
            var verifiedCount = await RunAsync(verifier, seed, verified, deadline.Token);
            if (verifiedCount != separator || !verified.AsSpan(0, verifiedCount).SequenceEqual(generated.AsSpan(0, separator)))
                throw new InvalidDataException("Generated wallet identity is inconsistent.");

            var address = Encoding.ASCII.GetString(verified, 0, verifiedCount);
            XrplTestnetSession.ValidateScope(address, "XRP", null, 2, 2);
            return (address, seed.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(generated);
            CryptographicOperations.ZeroMemory(verified);
        }
    }

    private async Task<int> RunAsync(string helper, ReadOnlyMemory<byte> input, byte[] output, CancellationToken token)
    {
        var settings = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(helper)!
        };
        settings.Environment.Clear();
        if (OperatingSystem.IsWindows())
            settings.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        settings.ArgumentList.Add(helper);
        using var process = Process.Start(settings) ?? throw new InvalidOperationException("Wallet identity helper unavailable.");
        try
        {
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.BaseStream.WriteAsync(input, token);
            process.StandardInput.Close();
            var count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(output, output.Length, false, token);
            if (count == output.Length) throw new InvalidDataException("Unexpected wallet identity helper output.");
            await process.WaitForExitAsync(token);
            await error;
            if (process.ExitCode != 0) throw new InvalidDataException("Wallet identity helper refused its input.");
            return count;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
