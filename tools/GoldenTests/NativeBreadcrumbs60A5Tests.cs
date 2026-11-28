using System.IO;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Native;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A5 task 5: the breadcrumb slots of the pass's new native calls. Every call site of DecodeFrame1, EstimateMotion (and the
/// ResolveMotionVectorHeap after it), CreateSwapChainForCompositionSurfaceHandle, SetColorSpace1 and OpenExistingHeapFromFileMapping is
/// bracketed by a GpuNativeBreadcrumbs ENTER named by NativeCallNames and its LEAVE, so a hang inside one names the call on disk; per-frame
/// calls use the hot (background-flushed) discipline, one-off calls write through. No vtable slot of these calls is reached any other way,
/// and DRED's GPU-side op names cover the command-list ones.
/// </summary>
public static class NativeBreadcrumbs60A5Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("native-breadcrumbs-60a5-names", "# NativeCallNames: one Interface::Method name per new native call, distinct; DRED knows the command-list ops.", Names);
        yield return GoldenKit.Case("native-breadcrumbs-60a5-sites", "# Each new native call sits between its ENTER and LEAVE; hot per frame, written through once.", Sites);
        yield return GoldenKit.Case("native-breadcrumbs-60a5-coverage", "# No call path to these native calls skips its breadcrumb (call sites = breadcrumbed sites).", Coverage);
    }

    private static void Names(Action<bool, string> expect)
    {
        string[] required = [NativeCallNames.DecodeFrame1, NativeCallNames.EstimateMotion, NativeCallNames.CreateSwapChainForCompositionSurfaceHandle, NativeCallNames.SetColorSpace1];
        expect(required.All(NativeCallNames.All.Contains), "NativeCallNames.All lists DecodeFrame1, EstimateMotion, CreateSwapChainForCompositionSurfaceHandle and SetColorSpace1");
        expect(NativeCallNames.All.Distinct().Count() == NativeCallNames.All.Count && NativeCallNames.All.All(n => n.Split("::").Length == 2 && n.Split("::").All(p => p.Length > 0)),
            "every name is a distinct Interface::Method (the breadcrumb line names the interface)");
        expect(NativeCallNames.DecodeFrame1.EndsWith("::DecodeFrame1", StringComparison.Ordinal) && NativeCallNames.EstimateMotion.EndsWith("::EstimateMotion", StringComparison.Ordinal)
               && NativeCallNames.CreateSwapChainForCompositionSurfaceHandle.StartsWith("IDXGIFactoryMedia::", StringComparison.Ordinal)
               && NativeCallNames.SetColorSpace1.StartsWith("IDXGISwapChain3::", StringComparison.Ordinal), "each name is the call's own interface and method");
        expect(D3D12.BreadcrumbOps.Contains("DecodeFrame1") && D3D12.BreadcrumbOps.Contains("EstimateMotion") && D3D12.BreadcrumbOps.Contains("ResolveMotionVectorHeap"),
            "DRED's auto-breadcrumb op names cover DecodeFrame1, EstimateMotion and ResolveMotionVectorHeap (the GPU-side trail)");
    }

    private static void Sites(Action<bool, string> expect)
    {
        var decoder = Source("Compositor", "D3D12VideoDecoder.cs");
        expect(Bracketed(decoder, "GpuNativeBreadcrumbs.EnterHot(NativeCallNames.DecodeFrame1)", "D3D12Video.DecodeFrame1("),
            "DecodeFrame1 (per decoded picture) sits in a hot breadcrumb");
        var motion = Source("Compositor", "HardwareMotion.cs");
        expect(Bracketed(motion, "GpuNativeBreadcrumbs.EnterHot(NativeCallNames.EstimateMotion)", "D3D12Motion.EstimateMotion("),
            "EstimateMotion (per estimate) sits in a hot breadcrumb");
        expect(Bracketed(motion, "GpuNativeBreadcrumbs.EnterHot(NativeCallNames.ResolveMotionVectorHeap)", "D3D12Motion.ResolveMotionVectorHeap("),
            "ResolveMotionVectorHeap (after each estimate) sits in a hot breadcrumb");
        var dxgi = Source("Services", "Gpu", "DxgiInterop.cs");
        expect(Bracketed(dxgi, "GpuNativeBreadcrumbs.Enter(NativeCallNames.CreateSwapChainForCompositionSurfaceHandle", "FactoryMediaCreateSwapChainForCompositionSurfaceHandle]", "crumb.Leave(hr)"),
            "CreateSwapChainForCompositionSurfaceHandle (once per surface) writes its ENTER through and leaves with its HRESULT");
        expect(Bracketed(dxgi, "GpuNativeBreadcrumbs.Enter(NativeCallNames.SetColorSpace1", "IDXGISwapChain3Slot.SetColorSpace1]", "crumb.Leave(hr)"),
            "SetColorSpace1 (once per swap chain colour) writes its ENTER through and leaves with its HRESULT");
        expect(Bracketed(Source("Compositor", "ReadbackRingEngine.cs"), "GpuNativeBreadcrumbs.Enter(NativeCallNames.OpenExistingHeapFromFileMapping)",
                "ID3D12Device3Slot.OpenExistingHeapFromFileMapping]"),
            "OpenExistingHeapFromFileMapping (once per readback section) writes its ENTER through");
    }

    private static void Coverage(Action<bool, string> expect)
    {
        var all = AllSources();
        (string Call, string Crumb, string What)[] pairs =
        [
            ("D3D12Video.DecodeFrame1(", "NativeCallNames.DecodeFrame1)", "DecodeFrame1"),
            ("D3D12Motion.EstimateMotion(", "NativeCallNames.EstimateMotion)", "EstimateMotion"),
            ("D3D12Motion.ResolveMotionVectorHeap(", "NativeCallNames.ResolveMotionVectorHeap)", "ResolveMotionVectorHeap"),
            ("FactoryMediaCreateSwapChainForCompositionSurfaceHandle]", "NativeCallNames.CreateSwapChainForCompositionSurfaceHandle,", "CreateSwapChainForCompositionSurfaceHandle"),
            ("IDXGISwapChain3Slot.SetColorSpace1]", "NativeCallNames.SetColorSpace1,", "SetColorSpace1"),
            ("ID3D12Device3Slot.OpenExistingHeapFromFileMapping]", "NativeCallNames.OpenExistingHeapFromFileMapping)", "OpenExistingHeapFromFileMapping"),
        ];
        foreach (var (call, crumb, what) in pairs)
        {
            var (calls, covered) = Covered(all, call, crumb);
            expect(calls >= 1 && covered == calls, $"{what}: {calls} call site(s), {covered} with their breadcrumb just before (every one bracketed)");
        }
    }

    // Occurrences of `call`, and how many have `crumb` in the few lines before them (an ENTER elsewhere does not count for a site).
    private static (int Calls, int Covered) Covered(string text, string call, string crumb)
    {
        var (calls, covered) = (0, 0);
        for (var at = text.IndexOf(call, StringComparison.Ordinal); at >= 0; at = text.IndexOf(call, at + call.Length, StringComparison.Ordinal))
        {
            calls++;
            var from = Math.Max(at - 900, 0);
            if (text.IndexOf(crumb, from, at - from, StringComparison.Ordinal) >= 0)
                covered++;
        }

        return (calls, covered);
    }

    // ----- Helpers -----

    // `enter`, then `call`, then `leave` within the few lines a breadcrumbed call takes.
    private static bool Bracketed(string text, string enter, string call, string leave = "crumb.Leave(")
    {
        var at = text.IndexOf(enter, StringComparison.Ordinal);
        if (at < 0)
            return false;
        var window = text.Substring(at, Math.Min(900, text.Length - at));
        var callAt = window.IndexOf(call, StringComparison.Ordinal);
        return callAt > 0 && window.IndexOf(leave, callAt, StringComparison.Ordinal) > callAt;
    }

    private static string Source(params string[] parts)
    {
        var path = Path.Combine([SourceProbe.Root, "src", .. parts]);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string AllSources()
    {
        var root = Path.Combine(SourceProbe.Root, "src");
        return Directory.Exists(root)
            ? string.Concat(Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).Select(File.ReadAllText))
            : "";
    }
}
