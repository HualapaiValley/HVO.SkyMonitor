using System.Net;
using System.Reflection;
using System.Text;
using HVO.SkyMonitor.CameraAgent.Cli.Client;
using Terminal.Gui.App;

namespace HVO.SkyMonitor.CameraAgent.Cli;

/// <summary>
/// What <c>hvo-sky</c> needs from the machine it runs on: its output, the environment, a way to ask a question or for a
/// secret, a clock, and the connection to CameraAgent. <see cref="System"/> is the real one; tests give their own,
/// pointing the connection at a fake API or an in-process CameraAgent.
/// </summary>
internal sealed class SkyCliHost
{
    /// <summary>Results, and JSON with <c>--json</c>.</summary>
    public required TextWriter Out { get; init; }

    /// <summary>Errors, progress and prompts, so <see cref="Out"/> stays clean for scripts.</summary>
    public required TextWriter Error { get; init; }

    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>The home directory, for the default credentials file when <c>XDG_CONFIG_HOME</c> is not set.</summary>
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// Reads one line for <paramref name="prompt"/>, without echoing it when the second argument is true. Returns null
    /// at the end of the input. The prompt goes to <see cref="Error"/>; with input redirected, no prompt is shown and the
    /// line is read as it is.
    /// </summary>
    public required Func<string, bool, string?> ReadLine { get; init; }

    /// <summary>True when a person can answer a prompt (the input is a terminal).</summary>
    public bool IsInteractive { get; init; }

    /// <summary>Reads the whole of standard input, for a file given as <c>-</c>.</summary>
    public Func<string> ReadAllInput { get; init; } = static () => Console.In.ReadToEnd();

    /// <summary>Opens redirected standard input for byte-limited document reads.</summary>
    public Func<Stream> OpenStandardInput { get; init; } = Console.OpenStandardInput;

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// How often <c>status --watch</c> reads the status by default, and how often a restart's or a rig's wait reads
    /// CameraAgent again.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The user this process runs as (its effective user ID), who must own the credentials file and its folder. Tests
    /// give another, to see a file that belongs to someone else refused.
    /// </summary>
    public uint UserId { get; init; } = SkyFileSystem.CurrentUserId;

    /// <summary>hvo-sky's own version: <c>&lt;version&gt;+&lt;commit&gt;</c>.</summary>
    public string ClientVersion { get; init; } = Version;

    /// <summary>
    /// The addresses bound to this machine's interfaces. Plain HTTP to one of them stays on this machine, so it is not
    /// warned about (#1384). Tests give their own.
    /// </summary>
    public Func<IReadOnlyCollection<IPAddress>> LocalAddresses { get; init; } = SkyAddress.InterfaceAddresses;

    /// <summary>
    /// The proxy a connection to CameraAgent goes through: <see cref="HttpClient.DefaultProxy"/>, from <c>http_proxy</c>,
    /// <c>no_proxy</c> and the like, which the connection's handler uses when it is given none. A request through a proxy
    /// leaves this machine, so plain HTTP to one of its own addresses is warned about unless the proxy bypasses it
    /// (#1384). A loopback address is reached directly, never through it (#1404). Tests give their own.
    /// </summary>
    public Func<IWebProxy?> Proxy { get; init; } = static () => HttpClient.DefaultProxy;

    /// <summary>For tests: the HTTP handler of every connection to CameraAgent.</summary>
    public Func<HttpMessageHandler>? CreateHandler { get; init; }

    /// <summary>True when the terminal interface can run: both standard input and output are a terminal.</summary>
    public bool HasTerminal { get; init; }

    /// <summary>
    /// Creates and initialises the Terminal.Gui application for <c>hvo-sky ui</c>. Tests give one on Terminal.Gui's
    /// in-memory driver with a virtual clock.
    /// </summary>
    public Func<IApplication> CreateApplication { get; init; } = CreateTerminalApplication;

    /// <summary>Runs the interface until it closes. Tests replace this and drive the window themselves.</summary>
    public Action<IApplication, IRunnable> RunApplication { get; init; } = RunTerminalApplication;

    /// <summary>Terminal.Gui on this process's terminal.</summary>
    public static IApplication CreateTerminalApplication()
    {
        var app = Application.Create();
        app.Init();
        return app;
    }

    /// <summary>Runs <paramref name="window"/> until it is stopped.</summary>
    public static void RunTerminalApplication(IApplication app, IRunnable window)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.Run(window);
    }

    /// <summary>This build's informational version, which <c>--version</c> prints.</summary>
    public static string Version { get; } =
        typeof(SkyCliHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    /// <summary>
    /// The console of this process. Output that cannot be written once the console is gone (the terminal closed) is
    /// dropped rather than failing the command.
    /// </summary>
    public static SkyCliHost System() => new()
    {
        Out = new SkyCliConsoleWriter(Console.Out),
        Error = new SkyCliConsoleWriter(Console.Error),
        IsInteractive = !Console.IsInputRedirected,
        HasTerminal = !Console.IsInputRedirected && !Console.IsOutputRedirected,
        ReadLine = ReadConsoleLine
    };

    private static string? ReadConsoleLine(string prompt, bool secret)
    {
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine();
        }

        Console.Error.Write(prompt);
        if (!secret)
        {
            return Console.ReadLine();
        }

        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key is ConsoleKey.C or ConsoleKey.D)
            {
                Console.Error.WriteLine();
                return null;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }
}

/// <summary>
/// Writes to the console, and drops what cannot be written once the console is gone: after SIGHUP a write to the
/// closed terminal throws <see cref="IOException"/>, and a command must still end with its exit code.
/// </summary>
internal sealed class SkyCliConsoleWriter(TextWriter inner) : TextWriter
{
    public override Encoding Encoding => inner.Encoding;

    public override IFormatProvider FormatProvider => inner.FormatProvider;

    [global::System.Diagnostics.CodeAnalysis.AllowNull]
    public override string NewLine
    {
        get => inner.NewLine;
        set => inner.NewLine = value;
    }

    public override void Write(char value) => Try(() => inner.Write(value));

    public override void Write(string? value) => Try(() => inner.Write(value));

    public override void Write(char[] buffer, int index, int count) => Try(() => inner.Write(buffer, index, count));

    public override void WriteLine() => Try(inner.WriteLine);

    public override void WriteLine(string? value) => Try(() => inner.WriteLine(value));

    public override void Flush() => Try(inner.Flush);

    private static void Try(Action write)
    {
        try
        {
            write();
        }
        catch (IOException)
        {
            // The console is gone.
        }
    }
}
