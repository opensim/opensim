#!/usr/bin/env bash
# Offline contract tests for Holoneon OpenSim (.NET 8). No simulator or network.
set -eu
bin=$(realpath "${1:-/opt/opensim/bin}")
dll="$bin/OpenSim.Region.ClientStack.LindenUDP.dll"
test -r "$dll" || { echo "Missing $dll" >&2; exit 2; }
command -v dotnet >/dev/null || { echo "Requires .NET 8 SDK" >&2; exit 2; }
sha256sum "$dll"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
cat > NuGet.Config <<'XML'
<configuration><packageSources><clear /></packageSources></configuration>
XML
cat > Test.csproj <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup>
<OutputType>Exe</OutputType>
<TargetFramework>net8.0</TargetFramework>
<ImplicitUsings>enable</ImplicitUsings>
<NuGetAudit>false</NuGetAudit>
</PropertyGroup>
</Project>
XML
cat > Program.cs <<'CS'
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
var dir = Path.GetDirectoryName(args[0])!;
var context = AssemblyLoadContext.Default;
context.Resolving += (ctx, name) => {
    var path = Path.Combine(dir, name.Name + ".dll");
    return File.Exists(path) ? ctx.LoadFromAssemblyPath(path) : null;
};
var lib = context.LoadFromAssemblyPath(args[0]);
Type T(string name) => lib.GetType("OpenSim.Region.ClientStack.LindenUDP." + name, true)!;
// Only the fields consumed by the texture-only path are needed.
// Skip constructors for types that would otherwise need a region and network.
object Stub(Type t) {
    var obj = RuntimeHelpers.GetUninitializedObject(t);
    GC.SuppressFinalize(obj);
    return obj;
}
var viewType = T("LLClientView");
var udpType = T("LLUDPClient");
var managerType = T("LLImageManager");
var imageType = T("J2KImage");
var check = viewType.GetMethod("HandleHasUpdates", flags)!;
var texture = Enum.Parse(check.GetParameters()[0].ParameterType, "Texture");
var active = viewType.GetProperty("IsActive", flags)!;
var manager = viewType.GetProperty("ImageManager", flags)!;
var scene = viewType.GetField("m_scene", flags)!;
var begin = udpType.GetMethod("BeginFireQueueEmpty", flags)!;
var running = udpType.GetField("QueueEmptyRunning", flags)!;
var ready = managerType.GetMethod("HasUpdates", flags)!;
var close = managerType.GetMethod("Close", flags)!;
var add = managerType.GetMethod("AddImageToQueue", flags)!;
var view = Stub(viewType);
scene.SetValue(view, Stub(scene.FieldType));
active.SetValue(view, true);
// Null asset service can log a missing fallback texture. No asset is sent.
var queue = Activator.CreateInstance(managerType, new object[] { null, null, null })!;
manager.SetValue(view, queue);
bool Poll() => (bool)check.Invoke(view, new[] { texture })!;
int failed = 0;
void Test(string label, Func<bool> test) {
    try {
        if (test()) { Console.WriteLine("PASS " + label); return; }
        Console.WriteLine("FAIL " + label + " (unexpected result)");
    } catch (Exception e) {
        Console.WriteLine("FAIL " + label + " " + e.GetBaseException());
    }
    failed++;
}
Test("active empty queue returns false", () => !Poll());
var image = Stub(imageType);
imageType.GetProperty("IsDecoded", flags)!.SetValue(image, true);
add.Invoke(queue, new[] { image });
Test("active decoded texture returns true", Poll);
if (failed != 0) { Console.WriteLine("Invalid controls. Discard this run."); return 2; }

// Evaluate a captured callback after the cleanup state changes.
// These are deterministic state checks, not a concurrent Close() invocation.
active.SetValue(view, false);
Test("inactive view ignores pending texture", () => !Poll());
close.Invoke(queue, null);
Test("closed manager ignores pending texture", () => !(bool)ready.Invoke(queue, null)!);
manager.SetValue(view, null);
Test("late callback after manager removal returns false", () => !Poll());
active.SetValue(view, true);
Test("missing manager with active flag still true returns false", () => !Poll());
Test("unsubscribed UDP client schedules no work", () => {
    var udp = Stub(udpType);
    begin.Invoke(udp, new[] { texture });
    return !(bool)running.GetValue(udp)!;
});
Console.WriteLine($"Failures: {failed}");
return failed == 0 ? 0 : 1;
CS
dotnet build Test.csproj -c Release --nologo -v:q || exit 2
dotnet bin/Release/net8.0/Test.dll "$dll"
