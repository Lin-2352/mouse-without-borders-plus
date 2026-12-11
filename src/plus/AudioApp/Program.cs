using MwbPlus.AudioApp;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
return await App.RunAsync(args, Console.Out, Console.Error, cts.Token);
