// ----- The D3D12 binding contract (Pass 6.0A): every D3D12 shader includes this -----
//
// Mirrors src\Compositor\D3D12\Dx12Descriptors.cs (Dx12Bindless) and Dx12PipelineCache.cs (Dx12RootSignatures) number for number:
//   root [0] CBV b0           PassConstants (as Common.hlsli declares it for the ported passes)
//   root [1] 16 constants b1  DrawIndices
//   root [2] SRV table t0-t15 (register-bound shaders), root [3] UAV table u0-u7
//   static samplers s0 LinearClamp, s1 PointClamp, s2 LinearBorder, s3 LinearWrap
// Shader Model 6.6 shaders index ResourceDescriptorHeap[] with the slots below (bindless devices: Dx12Capabilities.Bindless).
// Write 'half' (not float16_t) for 16-bit math: the build compiles each entry with -enable-16bit-types and, when that made it use native
// 16-bit operations, again as FP32 (<entry>.fp32.dxil) for GPUs without them (Pascal); DxilLibrary picks the variant.

#ifndef HANDPEG_BINDLESS_HLSLI
#define HANDPEG_BINDLESS_HLSLI

// Heap layout.
#define HP_NULL_TEXTURE2D       0
#define HP_NULL_RWTEXTURE2D     1
#define HP_NULL_TEXTURE3D       2
#define HP_LAYER_BASE           64
#define HP_SLOTS_PER_LAYER      16
#define HP_LAYER_COUNT          64
#define HP_PERSISTENT_BASE      1088
#define HP_FRAME_RING_BASE      8192
#define HP_HEAP_SIZE            16384

// A layer's reserved slots.
#define HP_LAYER_SOURCE         0
#define HP_LAYER_CHROMA         1
#define HP_LAYER_MASK           2
#define HP_LAYER_LUT            3
#define HP_LAYER_CURVE          4
#define HP_LAYER_STILL          5
#define HP_LAYER_DEPTH          6
#define HP_LAYER_MOTION_VECTORS 7
#define HP_LAYER_AI_MATTE       8
#define HP_LAYER_BACKDROP       9

// GpuLayerDescriptor.AiInputs bits.
#define HP_AI_DEPTH             1
#define HP_AI_MOTION_VECTORS    2
#define HP_AI_MATTE             4

uint HpLayerSlot(uint layer, uint kind) { return HP_LAYER_BASE + min(layer, HP_LAYER_COUNT - 1) * HP_SLOTS_PER_LAYER + kind; }

// Root constants b1: sixteen 32-bit values a pass sets per draw or dispatch (Dx12RootSignatures.DrawIndices).
struct HpDrawIndices
{
    uint Input;      // a heap index (SRV) or the first of several
    uint Output;     // a heap index (UAV)
    uint Aux;        // a second input
    uint Layer;      // the layer whose reserved slots apply
    uint Width;      // the output's size in pixels
    uint Height;
    uint Flags;
    uint Mip;
    float4 Values;   // pass parameters
    uint4 More;
};

ConstantBuffer<HpDrawIndices> HpDraw : register(b1);

SamplerState HpLinearClamp : register(s0);
SamplerState HpPointClamp : register(s1);
SamplerState HpLinearBorder : register(s2);
SamplerState HpLinearWrap : register(s3);

#if __SHADER_TARGET_MAJOR > 6 || (__SHADER_TARGET_MAJOR == 6 && __SHADER_TARGET_MINOR >= 6)
Texture2D<float4> HpTexture(uint index) { return ResourceDescriptorHeap[NonUniformResourceIndex(index)]; }
RWTexture2D<float4> HpRwTexture(uint index) { return ResourceDescriptorHeap[NonUniformResourceIndex(index)]; }
Texture3D<float4> HpVolume(uint index) { return ResourceDescriptorHeap[NonUniformResourceIndex(index)]; }
#endif

#endif
