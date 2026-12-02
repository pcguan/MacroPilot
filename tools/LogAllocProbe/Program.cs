using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

if (args.Length != 3 || args[0] != "--execute") return 2;
string assemblyPath = Path.GetFullPath(args[1]);
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string file = Path.Combine(Path.GetDirectoryName(assemblyPath)!, name.Name + ".dll");
    return File.Exists(file) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(file) : null;
};
var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
var type = assembly.GetType("MacroPilot.Services.RunTelemetry", true)!;
var telemetry = type.GetConstructors().Single().Invoke(new object?[] { null, null, 512, 512 * 1024 });
var log = (Action<string, string>)type.GetMethod("Log")!.CreateDelegate(typeof(Action<string, string>), telemetry);
for (int i = 0; i < 100000; i++) log("Info", "fixed allocation benchmark record");
var samples = new List<object>();
for (int sample = 0; sample < 5; sample++)
{
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    long before = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.StartNew();
    for (int i = 0; i < 500000; i++) log("Info", "fixed allocation benchmark record");
    double ms = clock.Elapsed.TotalMilliseconds;
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    samples.Add(new { events = 500000, ms, allocatedBytes = allocated, bytesPerEvent = allocated / 500000.0 });
}
File.WriteAllText(args[2], JsonSerializer.Serialize(new { version = assembly.GetName().Version!.ToString(), samples }));
Console.WriteLine("Allocation probe completed: " + assembly.GetName().Version);
return 0;
