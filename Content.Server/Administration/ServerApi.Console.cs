// #Cythisiax Added - server console over the server API, for the Server Console box on host.fallout14.com (the control panel). Runs one console
// command as the server itself (same as typing it in the server window) and sends back what it printed.
// Same admin.api_token check as the rest of the server API. Every command is written to the server log and the
// admin logs with who sent it.
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Content.Shared.Database;
using Robust.Server.ServerStatus;
using Robust.Shared.Console;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Content.Server.Administration;

public sealed partial class ServerApi
{
    private const int MaxConsoleOutput = 16000;

    private void RegisterConsoleHandlers()
    {
        RegisterActorHandler(HttpMethod.Post, "/admin/actions/console", ActionConsole);
    }

    private async Task ActionConsole(IStatusHandlerContext context, Actor actor)
    {
        var body = await ReadJson<ConsoleActionBody>(context);
        if (body == null)
            return;

        var command = body.Command.Trim();
        if (command.Length == 0)
        {
            await context.RespondJsonAsync(new { Error = "No command" }, HttpStatusCode.BadRequest);
            return;
        }

        _sawmill.Info($"Console command \"{command}\" by {FormatLogActor(actor)}.");

        var output = await RunOnMainThread(() =>
        {
            _adminLog.Add(LogType.Action, LogImpact.High, $"{FormatLogActor(actor)} ran server console command: {command}");

            var shell = new CapturingShell(_shell);
            var args = new List<string>();
            CommandParsing.ParseArguments(command, args);
            if (args.Count > 0 && _shell.AvailableCommands.TryGetValue(args[0], out var cmd))
            {
                var name = args[0];
                args.RemoveAt(0);
                try
                {
                    cmd.Execute(shell, command, args.ToArray());
                }
                catch (Exception e)
                {
                    shell.WriteError($"{name} failed: {e.Message}");
                }
            }
            else
            {
                // toolshed and anything else the normal console handles, its output goes to the server log
                _shell.ExecuteCommand(command);
                shell.WriteLine("(ran through the normal console, any output is in the server log)");
            }

            return shell.Text;
        });

        await context.RespondJsonAsync(new { Output = output });
    }

    private sealed class ConsoleActionBody
    {
        public required string Command { get; init; }
    }

    /// <summary>
    ///     A server-side shell that keeps what a command prints instead of only logging it.
    /// </summary>
    private sealed class CapturingShell(IConsoleHost host) : IConsoleShell
    {
        private readonly StringBuilder _out = new();

        public string Text => _out.Length > MaxConsoleOutput ? _out.ToString(0, MaxConsoleOutput) + "\n...cut off" : _out.ToString();

        public IConsoleHost ConsoleHost => host;
        public bool IsServer => true;
        public ICommonSession? Player => null;
        public bool IsLocal => true;

        public void ExecuteCommand(string command)
        {
            host.ExecuteCommand(null, command);
        }

        public void RemoteExecuteCommand(string command)
        {
        }

        public void WriteLine(string text)
        {
            _out.AppendLine(text);
        }

        public void WriteLine(FormattedMessage message)
        {
            _out.AppendLine(message.ToString());
        }

        public void WriteError(string text)
        {
            _out.AppendLine("ERROR: " + text);
        }

        public void Clear()
        {
        }
    }
}
