using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Debug;

namespace BetterSovereignBlade.Scripts.Debug;

public static class ModConsole
{
    private const int MaxPendingMessages = 64;
    private static readonly object LockObj = new();
    private static readonly Queue<string> Pending = new();

    public static bool VerboseLoggingEnabled { get; set; }

    public static void Print(string text, bool force = false)
    {
        if (!force && !VerboseLoggingEnabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (LockObj)
        {
            if (!TryGetConsole(out NDevConsole? console) || console == null)
            {
                while (Pending.Count >= MaxPendingMessages)
                {
                    Pending.Dequeue();
                }

                Pending.Enqueue(text);
                return;
            }

            while (Pending.Count > 0)
            {
                Send(console, Pending.Dequeue());
            }

            Send(console, text);
        }
    }

    private static bool TryGetConsole(out NDevConsole? console)
    {
        try
        {
            console = NDevConsole.Instance;
            return console != null && GodotObject.IsInstanceValid(console);
        }
        catch
        {
            console = null;
            return false;
        }
    }

    private static void Send(NDevConsole console, string text)
    {
        string oneLine = text.Replace("\r", "").Replace("\n", " \\n ");
        _ = console.ProcessNetCommand(null, $"mprint {oneLine}");
    }
}
