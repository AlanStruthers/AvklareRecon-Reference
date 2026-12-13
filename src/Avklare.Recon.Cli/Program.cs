using Avklare.Recon.Cli;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancellation.Cancel();
};
return await Commands.RunAsync(args, cancellation.Token);
