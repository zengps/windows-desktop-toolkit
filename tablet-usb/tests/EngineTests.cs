using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

internal static class EngineTests
{
    private static readonly string Self = Assembly.GetExecutingAssembly().Location;
    private static MethodInfo runProcess;

    private static ProcessStartInfo Command(string argument, bool redirect)
    {
        var info = new ProcessStartInfo(Self, argument);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = redirect;
        info.RedirectStandardError = redirect;
        if (redirect)
        {
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
        }
        return info;
    }

    private static int Run(string mode, Action<string> output)
    {
        try { return (int)runProcess.Invoke(null, new object[] { Command(mode, true), output }); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static int Fixture(string mode)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (mode == "--holder")
        {
            Thread.Sleep(15000);
            Console.WriteLine("late descendant output");
            return 0;
        }
        if (mode == "--inherited")
        {
            using (Process child = Process.Start(Command("--holder", false)))
                Console.WriteLine("HOLDER:" + child.Id);
            Console.Error.WriteLine("device unauthorized");
            return 23;
        }
        if (mode == "--callback-error")
        {
            Console.WriteLine("before callback error");
            Thread.Sleep(300);
            Console.Error.WriteLine("operation still completes");
            return 5;
        }
        for (int i = 0; i < 1000; i++)
        {
            Console.WriteLine("stdout:" + i);
            Console.Error.WriteLine("stderr:" + i);
        }
        Console.Write("状态：已结束");
        Console.Error.Write("final stderr without newline");
        return 7;
    }

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0].StartsWith("--", StringComparison.Ordinal)) return Fixture(args[0]);
        try
        {
            Require(args.Length == 1, "Pass the built TabletUsb.exe path.");
            runProcess = Assembly.LoadFrom(Path.GetFullPath(args[0])).GetType("Engine", true)
                .GetMethod("RunProcess", BindingFlags.Static | BindingFlags.NonPublic);
            Require(runProcess != null, "Engine.RunProcess not found.");
            var lines = new List<string>();
            int code = Run("--normal", lines.Add);
            Require(code == 7, "Normal child exit code was lost.");
            for (int i = 0; i < 1000; i++)
                Require(lines.Contains("stdout:" + i) && lines.Contains("stderr:" + i), "Output lost at " + i);
            Require(lines.Contains("状态：已结束") && lines.Contains("final stderr without newline"), "Final partial line or UTF-8 was lost.");
            Console.WriteLine("PASS: both streams, UTF-8, final partial lines, nonzero exit code.");

            int holder = 0;
            int callbacks = 0;
            lines.Clear();
            var elapsed = Stopwatch.StartNew();
            try
            {
                code = Run("--inherited", delegate(string line)
                {
                    lines.Add(line);
                    Interlocked.Increment(ref callbacks);
                    if (line.StartsWith("HOLDER:", StringComparison.Ordinal)) holder = Int32.Parse(line.Substring(7));
                });
                elapsed.Stop();
                Require(code == 23, "Inherited pipe changed the actual child exit code.");
                Require(lines.Contains("device unauthorized"), "Inherited pipe lost the failure detail.");
                Require(elapsed.ElapsedMilliseconds < 7000, "Child exit still waits for descendant EOF.");
                Require(holder != 0, "Fixture did not publish its descendant PID.");
                using (Process descendant = Process.GetProcessById(holder))
                {
                    Require(!descendant.HasExited, "Engine killed the detached descendant.");
                    int before = callbacks;
                    descendant.Kill();
                    Require(descendant.WaitForExit(3000), "Fixture cleanup timed out.");
                    Thread.Sleep(200);
                    Require(before == callbacks, "Output callback ran after RunProcess returned.");
                }
                holder = 0;
                Console.WriteLine("PASS: inherited pipe returns in {0} ms, preserves exit 23, leaves descendant alive, no late callbacks.", elapsed.ElapsedMilliseconds);
            }
            finally
            {
                if (holder != 0)
                {
                    try { using (Process descendant = Process.GetProcessById(holder)) { if (!descendant.HasExited) descendant.Kill(); } }
                    catch (ArgumentException) { }
                }
            }

            var expected = new IOException("journal unavailable");
            Exception caught = null;
            elapsed.Restart();
            try { Run("--callback-error", delegate { throw expected; }); }
            catch (IOException error) { caught = error; }
            Require(Object.ReferenceEquals(caught, expected), "Output failure was swallowed or crashed the reader.");
            Require(elapsed.ElapsedMilliseconds >= 250, "Output error interrupted a running operation.");
            Console.WriteLine("PASS: output errors surface after the operation exits.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
