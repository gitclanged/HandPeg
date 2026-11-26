using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// The foundation's compute kernels (Shaders\Foundation.hlsl) under the standard root signature, on bindless devices
/// (<see cref="Dx12Capabilities.Bindless"/>; false otherwise, and the caller draws a clear or a copy its own way).
/// </summary>
internal static unsafe class Dx12Kernels
{
    /// <summary>Fills the UAV at heap index <paramref name="uav"/> (width x height) with <paramref name="value"/>.</summary>
    public static bool Clear(Dx12Device gpu, Dx12CommandList list, uint uav, int width, int height, System.Numerics.Vector4 value)
    {
        if (!gpu.Capabilities.Bindless)
            return false;
        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        indices[1] = uav;
        indices[4] = (uint)width;
        indices[5] = (uint)height;
        *(System.Numerics.Vector4*)(indices + 8) = value;
        Run(gpu, list, "CSClearFloat4", indices, width, height);
        return true;
    }

    /// <summary>Copies the SRV at <paramref name="srv"/> into the UAV at <paramref name="uav"/> (both width x height), converting formats.</summary>
    public static bool Copy(Dx12Device gpu, Dx12CommandList list, uint srv, uint uav, int width, int height)
    {
        if (!gpu.Capabilities.Bindless)
            return false;
        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        indices[0] = srv;
        indices[1] = uav;
        indices[4] = (uint)width;
        indices[5] = (uint)height;
        Run(gpu, list, "CSCopyFloat4", indices, width, height);
        return true;
    }

    // 8 x 8 thread groups over the target (the kernels' [numthreads(8, 8, 1)]).
    private static void Run(Dx12Device gpu, Dx12CommandList list, string entry, uint* indices, int width, int height)
    {
        var state = gpu.Pipelines.Compute(entry + "|standard", entry);
        list.List.SetComputeRootSignature(gpu.Pipelines.RootSignature);
        list.List.SetPipelineState(state);
        list.List.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
        list.Dispatch((uint)(Math.Max(width, 1) + 7) / 8, (uint)(Math.Max(height, 1) + 7) / 8);
    }
}
