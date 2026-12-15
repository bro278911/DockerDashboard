using System.Text;
using DockerDashboard.Cli;

Console.OutputEncoding = Encoding.UTF8;
var (exitCode, output) = await CliPipe.SendAsync(CliPipe.DefaultName, args,
    Environment.GetEnvironmentVariable(CliPipe.OwnerEnvironmentVariable), CancellationToken.None);
if (output.Length > 0) Console.Out.WriteLine(output);
return exitCode;
