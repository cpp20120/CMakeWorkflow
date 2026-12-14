if (args is ["wait", string marker])
{
    global::System.IO.File.WriteAllText(marker, "started");
    await global::System.Threading.Tasks.Task.Delay(global::System.TimeSpan.FromMinutes(5));
    return;
}

if (args is ["crash"])
{
    global::System.Diagnostics.Process.GetCurrentProcess().Kill();
}

global::System.Console.WriteLine("Hello from CMakeWorkflow's .NET fixture.");
