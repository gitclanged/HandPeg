namespace HandPegApp.Compositor.Native;

// ----- COM vtable slots by name -----
// COM methods are called through vtable slots (Com.Table(p)[slot]); a wrong slot silently calls another method with the wrong arguments
// (undefined behaviour inside MF or a driver). Each interface's slots are defined once here, offset from its base interface's End (method
// count through the base), never as bare numbers at call sites, so a base-count error shows in one place (exercised by the hot-path
// goldens). Order follows SDK header declaration order (verified against Windows.Win32.winmd).

/// <summary>IUnknown: QueryInterface 0, AddRef 1, Release 2.</summary>
internal static class IUnknownSlot
{
    public const int End = 3;
}

/// <summary>IMFAttributes (mfobjects.h), after IUnknown.</summary>
internal static class IMFAttributesSlot
{
    public const int GetUINT32 = IUnknownSlot.End + 4, GetUINT64 = IUnknownSlot.End + 5, GetGUID = IUnknownSlot.End + 7,
        GetAllocatedString = IUnknownSlot.End + 10, GetBlobSize = IUnknownSlot.End + 11, GetBlob = IUnknownSlot.End + 12,
        SetUINT32 = IUnknownSlot.End + 18, SetUINT64 = IUnknownSlot.End + 19, SetGUID = IUnknownSlot.End + 21, SetBlob = IUnknownSlot.End + 23,
        SetUnknown = IUnknownSlot.End + 24, GetCount = IUnknownSlot.End + 27;

    /// <summary>GetItem ... CopyAllItems: 30 methods.</summary>
    public const int End = IUnknownSlot.End + 30;
}

/// <summary>IMFSample (mfobjects.h), after IMFAttributes.</summary>
internal static class IMFSampleSlot
{
    public const int GetSampleTime = IMFAttributesSlot.End + 2, SetSampleTime = IMFAttributesSlot.End + 3, GetSampleDuration = IMFAttributesSlot.End + 4,
        SetSampleDuration = IMFAttributesSlot.End + 5, GetBufferCount = IMFAttributesSlot.End + 6, GetBufferByIndex = IMFAttributesSlot.End + 7,
        ConvertToContiguousBuffer = IMFAttributesSlot.End + 8, AddBuffer = IMFAttributesSlot.End + 9;
}

/// <summary>IMFActivate (mfobjects.h), after IMFAttributes.</summary>
internal static class IMFActivateSlot
{
    public const int ActivateObject = IMFAttributesSlot.End, ShutdownObject = IMFAttributesSlot.End + 1;
}

/// <summary>IMFMediaEvent (mfobjects.h), after IMFAttributes.</summary>
internal static class IMFMediaEventSlot
{
    public const int GetEventType = IMFAttributesSlot.End, GetStatus = IMFAttributesSlot.End + 2;
}

/// <summary>IMFMediaBuffer (mfobjects.h): Lock, Unlock, GetCurrentLength, SetCurrentLength, GetMaxLength.</summary>
internal static class IMFMediaBufferSlot
{
    public const int Lock = IUnknownSlot.End, Unlock = IUnknownSlot.End + 1, SetCurrentLength = IUnknownSlot.End + 3, GetMaxLength = IUnknownSlot.End + 4;
}

/// <summary>IMF2DBuffer (mfobjects.h): Lock2D, Unlock2D, ...</summary>
internal static class IMF2DBufferSlot
{
    public const int Lock2D = IUnknownSlot.End, Unlock2D = IUnknownSlot.End + 1;
}

/// <summary>IMFDXGIBuffer (mfobjects.h): GetResource, GetSubresourceIndex, ...</summary>
internal static class IMFDXGIBufferSlot
{
    public const int GetResource = IUnknownSlot.End, GetSubresourceIndex = IUnknownSlot.End + 1;
}

/// <summary>IMFDXGIDeviceManager (mfobjects.h): CloseDeviceHandle, GetVideoService, LockDevice, OpenDeviceHandle, ResetDevice, ...</summary>
internal static class IMFDXGIDeviceManagerSlot
{
    public const int ResetDevice = IUnknownSlot.End + 4;
}

/// <summary>IMFSourceReader (mfreadwrite.h).</summary>
internal static class IMFSourceReaderSlot
{
    public const int SetStreamSelection = IUnknownSlot.End + 1, GetNativeMediaType = IUnknownSlot.End + 2, GetCurrentMediaType = IUnknownSlot.End + 3,
        SetCurrentMediaType = IUnknownSlot.End + 4, SetCurrentPosition = IUnknownSlot.End + 5, ReadSample = IUnknownSlot.End + 6, Flush = IUnknownSlot.End + 7,
        GetPresentationAttribute = IUnknownSlot.End + 9;
}

/// <summary>IMFTransform (mftransform.h).</summary>
internal static class IMFTransformSlot
{
    public const int GetOutputStreamInfo = IUnknownSlot.End + 4, GetAttributes = IUnknownSlot.End + 5, GetInputAvailableType = IUnknownSlot.End + 10,
        GetOutputAvailableType = IUnknownSlot.End + 11, SetInputType = IUnknownSlot.End + 12, SetOutputType = IUnknownSlot.End + 13,
        GetOutputCurrentType = IUnknownSlot.End + 15, ProcessMessage = IUnknownSlot.End + 20, ProcessInput = IUnknownSlot.End + 21,
        ProcessOutput = IUnknownSlot.End + 22;
}

/// <summary>IMFMediaEventGenerator (mfobjects.h): GetEvent, ...</summary>
internal static class IMFMediaEventGeneratorSlot
{
    public const int GetEvent = IUnknownSlot.End;
}

/// <summary>ICodecAPI (strmif.h): IsSupported, IsModifiable, GetParameterRange, GetParameterValues, GetDefaultValue, GetValue, SetValue, ...</summary>
internal static class ICodecAPISlot
{
    public const int IsModifiable = IUnknownSlot.End + 1, SetValue = IUnknownSlot.End + 6;
}

// ----- DXGI (dxgi.h, dxgi1_2.h to dxgi1_6.h) -----

/// <summary>IDXGIObject: SetPrivateData, SetPrivateDataInterface, GetPrivateData, GetParent.</summary>
internal static class IDXGIObjectSlot
{
    public const int GetParent = IUnknownSlot.End + 3, End = IUnknownSlot.End + 4;
}

/// <summary>IDXGIDeviceSubObject: GetDevice.</summary>
internal static class IDXGIDeviceSubObjectSlot
{
    public const int End = IDXGIObjectSlot.End + 1;
}

/// <summary>IDXGIFactory: EnumAdapters, MakeWindowAssociation, GetWindowAssociation, CreateSwapChain, CreateSoftwareAdapter.</summary>
internal static class IDXGIFactorySlot
{
    public const int EnumAdapters = IDXGIObjectSlot.End, MakeWindowAssociation = IDXGIObjectSlot.End + 1, End = IDXGIObjectSlot.End + 5;
}

/// <summary>IDXGIFactory1: EnumAdapters1, IsCurrent.</summary>
internal static class IDXGIFactory1Slot
{
    public const int EnumAdapters1 = IDXGIFactorySlot.End, End = IDXGIFactorySlot.End + 2;
}

/// <summary>IDXGIFactory2: IsWindowedStereoEnabled, CreateSwapChainForHwnd, ... CreateSwapChainForComposition (11 methods).</summary>
internal static class IDXGIFactory2Slot
{
    public const int CreateSwapChainForHwnd = IDXGIFactory1Slot.End + 1, End = IDXGIFactory1Slot.End + 11;
}

/// <summary>IDXGIFactory6: EnumAdapterByGpuPreference, after IDXGIFactory3 (1 method), IDXGIFactory4 (2) and IDXGIFactory5 (1).</summary>
internal static class IDXGIFactory6Slot
{
    public const int EnumAdapterByGpuPreference = IDXGIFactory5Slot.End, End = IDXGIFactory5Slot.End + 1;
}

/// <summary>IDXGIAdapter: EnumOutputs, GetDesc, CheckInterfaceSupport.</summary>
internal static class IDXGIAdapterSlot
{
    public const int GetDesc = IDXGIObjectSlot.End + 1, CheckInterfaceSupport = IDXGIObjectSlot.End + 2, End = IDXGIObjectSlot.End + 3;
}

/// <summary>IDXGIAdapter1: GetDesc1.</summary>
internal static class IDXGIAdapter1Slot
{
    public const int GetDesc1 = IDXGIAdapterSlot.End, End = IDXGIAdapterSlot.End + 1;
}

/// <summary>IDXGIAdapter3: QueryVideoMemoryInfo, SetVideoMemoryReservation, ..., after IDXGIAdapter2's GetDesc2 and the two content-protection methods.</summary>
internal static class IDXGIAdapter3Slot
{
    public const int QueryVideoMemoryInfo = IDXGIAdapter1Slot.End + 3, SetVideoMemoryReservation = IDXGIAdapter1Slot.End + 4,
        RegisterVideoMemoryBudgetChangeNotificationEvent = IDXGIAdapter1Slot.End + 5, UnregisterVideoMemoryBudgetChangeNotification = IDXGIAdapter1Slot.End + 6,
        End = IDXGIAdapter1Slot.End + 7;
}

/// <summary>IDXGIDevice: GetAdapter, CreateSurface, QueryResourceResidency, SetGPUThreadPriority, GetGPUThreadPriority.</summary>
internal static class IDXGIDeviceSlot
{
    public const int GetAdapter = IDXGIObjectSlot.End, End = IDXGIObjectSlot.End + 5;
}

/// <summary>IDXGIDevice3: Trim, after IDXGIDevice1 (2 methods) and IDXGIDevice2 (3).</summary>
internal static class IDXGIDevice3Slot
{
    public const int Trim = IDXGIDeviceSlot.End + 5;
}

/// <summary>IDXGIResource (4 methods) then IDXGIResource1: CreateSubresourceSurface, CreateSharedHandle.</summary>
internal static class IDXGIResource1Slot
{
    public const int CreateSharedHandle = IDXGIDeviceSubObjectSlot.End + 5;
}

/// <summary>IDXGIKeyedMutex: AcquireSync, ReleaseSync.</summary>
internal static class IDXGIKeyedMutexSlot
{
    public const int AcquireSync = IDXGIDeviceSubObjectSlot.End, ReleaseSync = IDXGIDeviceSubObjectSlot.End + 1;
}

/// <summary>IDXGISwapChain: Present, GetBuffer, SetFullscreenState, GetFullscreenState, GetDesc, ResizeBuffers, ... GetLastPresentCount.</summary>
internal static class IDXGISwapChainSlot
{
    public const int Present = IDXGIDeviceSubObjectSlot.End, GetBuffer = IDXGIDeviceSubObjectSlot.End + 1, ResizeBuffers = IDXGIDeviceSubObjectSlot.End + 5,
        GetFrameStatistics = IDXGIDeviceSubObjectSlot.End + 8, GetLastPresentCount = IDXGIDeviceSubObjectSlot.End + 9, End = IDXGIDeviceSubObjectSlot.End + 10;
}

/// <summary>IDXGISwapChain2: SetSourceSize, GetSourceSize, SetMaximumFrameLatency, GetMaximumFrameLatency, GetFrameLatencyWaitableObject, ... (7), after IDXGISwapChain1 (11).</summary>
internal static class IDXGISwapChain2Slot
{
    public const int SetMaximumFrameLatency = IDXGISwapChain1Slot.End + 2, GetFrameLatencyWaitableObject = IDXGISwapChain1Slot.End + 4,
        End = IDXGISwapChain1Slot.End + 7;
}

// ----- Direct3D 11 (d3d11.h, d3d11_1.h) -----

/// <summary>ID3D11Device, in its declaration order (CreateBuffer first, GetExceptionMode last).</summary>
internal static class ID3D11DeviceSlot
{
    public const int CreateBuffer = IUnknownSlot.End, CreateTexture2D = IUnknownSlot.End + 2, CreateTexture3D = IUnknownSlot.End + 3,
        CreateShaderResourceView = IUnknownSlot.End + 4, CreateRenderTargetView = IUnknownSlot.End + 6, CreateVertexShader = IUnknownSlot.End + 9,
        CreatePixelShader = IUnknownSlot.End + 12, CreateBlendState = IUnknownSlot.End + 17, CreateRasterizerState = IUnknownSlot.End + 19,
        CreateSamplerState = IUnknownSlot.End + 20, CreateQuery = IUnknownSlot.End + 21, GetDeviceRemovedReason = IUnknownSlot.End + 36,
        GetImmediateContext = IUnknownSlot.End + 37, End = IUnknownSlot.End + 40;
}

/// <summary>ID3D11Device1: OpenSharedResourceByName (its seventh method).</summary>
internal static class ID3D11Device1Slot
{
    public const int OpenSharedResourceByName = ID3D11DeviceSlot.End + 6;
}

/// <summary>ID3D11DeviceChild: GetDevice, GetPrivateData, SetPrivateData, SetPrivateDataInterface.</summary>
internal static class ID3D11DeviceChildSlot
{
    public const int End = IUnknownSlot.End + 4;
}

/// <summary>ID3D11Resource: GetType, SetEvictionPriority, GetEvictionPriority.</summary>
internal static class ID3D11ResourceSlot
{
    public const int End = ID3D11DeviceChildSlot.End + 3;
}

/// <summary>ID3D11Texture2D: GetDesc.</summary>
internal static class ID3D11Texture2DSlot
{
    public const int GetDesc = ID3D11ResourceSlot.End;
}

/// <summary>ID3D11DeviceContext, in its declaration order (VSSetConstantBuffers first). <see cref="EndQuery"/> is the method named End.</summary>
internal static class ID3D11DeviceContextSlot
{
    private const int First = ID3D11DeviceChildSlot.End;

    public const int VSSetConstantBuffers = First, PSSetShaderResources = First + 1, PSSetShader = First + 2, PSSetSamplers = First + 3,
        VSSetShader = First + 4, Draw = First + 6, Map = First + 7, Unmap = First + 8, PSSetConstantBuffers = First + 9, IASetInputLayout = First + 10,
        IASetPrimitiveTopology = First + 17, Begin = First + 20, EndQuery = First + 21, GetData = First + 22, OMSetRenderTargets = First + 26,
        OMSetBlendState = First + 28, RSSetState = First + 36, RSSetViewports = First + 37, RSSetScissorRects = First + 38,
        CopySubresourceRegion = First + 39, CopyResource = First + 40, UpdateSubresource = First + 41, ClearRenderTargetView = First + 43,
        ClearState = First + 103, Flush = First + 104;
}

/// <summary>ID3D11VideoDevice: ... GetVideoDecoderProfileCount, GetVideoDecoderProfile (its ninth and tenth methods).</summary>
internal static class ID3D11VideoDeviceSlot
{
    public const int GetVideoDecoderProfileCount = IUnknownSlot.End + 8, GetVideoDecoderProfile = IUnknownSlot.End + 9;
}

/// <summary>ID3D11Multithread: Enter, Leave, SetMultithreadProtected, GetMultithreadProtected.</summary>
internal static class ID3D11MultithreadSlot
{
    public const int SetMultithreadProtected = IUnknownSlot.End + 2;
}

// ----- DXCore (dxcore_interface.h) -----

/// <summary>IDXCoreAdapterFactory: CreateAdapterList, GetAdapterByLuid, ...</summary>
internal static class IDXCoreAdapterFactorySlot
{
    public const int CreateAdapterList = IUnknownSlot.End, GetAdapterByLuid = IUnknownSlot.End + 1;
}

/// <summary>IDXCoreAdapterList: GetAdapter, GetAdapterCount, ...</summary>
internal static class IDXCoreAdapterListSlot
{
    public const int GetAdapter = IUnknownSlot.End, GetAdapterCount = IUnknownSlot.End + 1;
}

/// <summary>IDXCoreAdapter: IsValid, IsAttributeSupported, IsPropertySupported, GetProperty, GetPropertySize, ...</summary>
internal static class IDXCoreAdapterSlot
{
    public const int IsAttributeSupported = IUnknownSlot.End + 1, IsPropertySupported = IUnknownSlot.End + 2, GetProperty = IUnknownSlot.End + 3,
        GetPropertySize = IUnknownSlot.End + 4;
}

// ----- WASAPI and the device enumerator (mmdeviceapi.h, audioclient.h, propsys.h) -----

/// <summary>IMMDeviceEnumerator: EnumAudioEndpoints, GetDefaultAudioEndpoint, GetDevice, RegisterEndpointNotificationCallback, Unregister....</summary>
internal static class IMMDeviceEnumeratorSlot
{
    public const int EnumAudioEndpoints = IUnknownSlot.End, GetDefaultAudioEndpoint = IUnknownSlot.End + 1, GetDevice = IUnknownSlot.End + 2,
        RegisterEndpointNotificationCallback = IUnknownSlot.End + 3, UnregisterEndpointNotificationCallback = IUnknownSlot.End + 4;
}

/// <summary>IMMDeviceCollection: GetCount, Item.</summary>
internal static class IMMDeviceCollectionSlot
{
    public const int GetCount = IUnknownSlot.End, Item = IUnknownSlot.End + 1;
}

/// <summary>IMMDevice: Activate, OpenPropertyStore, GetId, GetState.</summary>
internal static class IMMDeviceSlot
{
    public const int Activate = IUnknownSlot.End, OpenPropertyStore = IUnknownSlot.End + 1, GetId = IUnknownSlot.End + 2;
}

/// <summary>IPropertyStore: GetCount, GetAt, GetValue, SetValue, Commit.</summary>
internal static class IPropertyStoreSlot
{
    public const int GetValue = IUnknownSlot.End + 2;
}

/// <summary>IAudioClient: Initialize, GetBufferSize, GetStreamLatency, GetCurrentPadding, IsFormatSupported, GetMixFormat, ... GetService.</summary>
internal static class IAudioClientSlot
{
    public const int Initialize = IUnknownSlot.End, GetBufferSize = IUnknownSlot.End + 1, GetStreamLatency = IUnknownSlot.End + 2,
        GetCurrentPadding = IUnknownSlot.End + 3, GetMixFormat = IUnknownSlot.End + 5, GetDevicePeriod = IUnknownSlot.End + 6, Start = IUnknownSlot.End + 7,
        Stop = IUnknownSlot.End + 8, Reset = IUnknownSlot.End + 9, SetEventHandle = IUnknownSlot.End + 10, GetService = IUnknownSlot.End + 11,
        End = IUnknownSlot.End + 12;
}

/// <summary>IAudioClient3: GetSharedModeEnginePeriod, GetCurrentSharedModeEnginePeriod, InitializeSharedAudioStream, after IAudioClient2 (3).</summary>
internal static class IAudioClient3Slot
{
    public const int GetSharedModeEnginePeriod = IAudioClientSlot.End + 3, InitializeSharedAudioStream = IAudioClientSlot.End + 5;
}

/// <summary>IAudioRenderClient: GetBuffer, ReleaseBuffer.</summary>
internal static class IAudioRenderClientSlot
{
    public const int GetBuffer = IUnknownSlot.End, ReleaseBuffer = IUnknownSlot.End + 1;
}

/// <summary>IAudioCaptureClient: GetBuffer, ReleaseBuffer, GetNextPacketSize.</summary>
internal static class IAudioCaptureClientSlot
{
    public const int GetBuffer = IUnknownSlot.End, ReleaseBuffer = IUnknownSlot.End + 1, GetNextPacketSize = IUnknownSlot.End + 2;
}

/// <summary>IAudioClock: GetFrequency, GetPosition, GetCharacteristics.</summary>
internal static class IAudioClockSlot
{
    public const int GetFrequency = IUnknownSlot.End, GetPosition = IUnknownSlot.End + 1;
}

// ----- Direct3D 12 (d3d12.h, Agility SDK 1.620; generated from the header's C vtables, DECLSPEC_XFGVIRT order) -----

/// <summary>ID3D12Object (d3d12.h), after IUnknown: 4 methods, slots 3..6.</summary>
internal static class ID3D12ObjectSlot
{
    private const int First = IUnknownSlot.End;

    public const int GetPrivateData = First, SetPrivateData = First + 1, SetPrivateDataInterface = First + 2, SetName = First + 3;

    public const int End = First + 4;
}

/// <summary>ID3D12DeviceChild (d3d12.h), after ID3D12Object: 1 methods, slots 7..7.</summary>
internal static class ID3D12DeviceChildSlot
{
    private const int First = ID3D12ObjectSlot.End;

    public const int GetDevice = First;

    public const int End = First + 1;
}

/// <summary>ID3D12Pageable (d3d12.h): no methods of its own after ID3D12DeviceChild.</summary>
internal static class ID3D12PageableSlot
{
    public const int End = ID3D12DeviceChildSlot.End;
}

/// <summary>ID3D12Heap (d3d12.h), after ID3D12Pageable: 1 methods, slots 8..8.</summary>
internal static class ID3D12HeapSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int GetDesc = First;

    public const int End = First + 1;
}

/// <summary>ID3D12Resource (d3d12.h), after ID3D12Pageable: 7 methods, slots 8..14.</summary>
internal static class ID3D12ResourceSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int Map = First, Unmap = First + 1, GetDesc = First + 2, GetGPUVirtualAddress = First + 3,
        WriteToSubresource = First + 4, ReadFromSubresource = First + 5, GetHeapProperties = First + 6;

    public const int End = First + 7;
}

/// <summary>ID3D12CommandAllocator (d3d12.h), after ID3D12Pageable: 1 methods, slots 8..8.</summary>
internal static class ID3D12CommandAllocatorSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int Reset = First;

    public const int End = First + 1;
}

/// <summary>ID3D12Fence (d3d12.h), after ID3D12Pageable: 3 methods, slots 8..10.</summary>
internal static class ID3D12FenceSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int GetCompletedValue = First, SetEventOnCompletion = First + 1, Signal = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12Fence1 (d3d12.h), after ID3D12Fence: 1 methods, slots 11..11.</summary>
internal static class ID3D12Fence1Slot
{
    private const int First = ID3D12FenceSlot.End;

    public const int GetCreationFlags = First;

    public const int End = First + 1;
}

/// <summary>ID3D12PipelineState (d3d12.h), after ID3D12Pageable: 1 methods, slots 8..8.</summary>
internal static class ID3D12PipelineStateSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int GetCachedBlob = First;

    public const int End = First + 1;
}

/// <summary>ID3D12DescriptorHeap (d3d12.h), after ID3D12Pageable: 3 methods, slots 8..10.</summary>
internal static class ID3D12DescriptorHeapSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int GetDesc = First, GetCPUDescriptorHandleForHeapStart = First + 1, GetGPUDescriptorHandleForHeapStart = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12CommandList (d3d12.h), after ID3D12DeviceChild: 1 methods, slots 8..8.</summary>
internal static class ID3D12CommandListSlot
{
    private const int First = ID3D12DeviceChildSlot.End;

    public const int GetCommandListType = First;

    public const int End = First + 1;
}

/// <summary>ID3D12GraphicsCommandList (d3d12.h), after ID3D12CommandList: 51 methods, slots 9..59.</summary>
internal static class ID3D12GraphicsCommandListSlot
{
    private const int First = ID3D12CommandListSlot.End;

    public const int Close = First, Reset = First + 1, ClearState = First + 2, DrawInstanced = First + 3,
        DrawIndexedInstanced = First + 4, Dispatch = First + 5, CopyBufferRegion = First + 6, CopyTextureRegion = First + 7,
        CopyResource = First + 8, CopyTiles = First + 9, ResolveSubresource = First + 10, IASetPrimitiveTopology = First + 11,
        RSSetViewports = First + 12, RSSetScissorRects = First + 13, OMSetBlendFactor = First + 14, OMSetStencilRef = First + 15,
        SetPipelineState = First + 16, ResourceBarrier = First + 17, ExecuteBundle = First + 18, SetDescriptorHeaps = First + 19,
        SetComputeRootSignature = First + 20, SetGraphicsRootSignature = First + 21, SetComputeRootDescriptorTable = First + 22, SetGraphicsRootDescriptorTable = First + 23,
        SetComputeRoot32BitConstant = First + 24, SetGraphicsRoot32BitConstant = First + 25, SetComputeRoot32BitConstants = First + 26, SetGraphicsRoot32BitConstants = First + 27,
        SetComputeRootConstantBufferView = First + 28, SetGraphicsRootConstantBufferView = First + 29, SetComputeRootShaderResourceView = First + 30, SetGraphicsRootShaderResourceView = First + 31,
        SetComputeRootUnorderedAccessView = First + 32, SetGraphicsRootUnorderedAccessView = First + 33, IASetIndexBuffer = First + 34, IASetVertexBuffers = First + 35,
        SOSetTargets = First + 36, OMSetRenderTargets = First + 37, ClearDepthStencilView = First + 38, ClearRenderTargetView = First + 39,
        ClearUnorderedAccessViewUint = First + 40, ClearUnorderedAccessViewFloat = First + 41, DiscardResource = First + 42, BeginQuery = First + 43,
        EndQuery = First + 44, ResolveQueryData = First + 45, SetPredication = First + 46, SetMarker = First + 47,
        BeginEvent = First + 48, EndEvent = First + 49, ExecuteIndirect = First + 50;

    public const int End = First + 51;
}

/// <summary>ID3D12GraphicsCommandList1 (d3d12.h), after ID3D12GraphicsCommandList: 6 methods, slots 60..65.</summary>
internal static class ID3D12GraphicsCommandList1Slot
{
    private const int First = ID3D12GraphicsCommandListSlot.End;

    public const int AtomicCopyBufferUINT = First, AtomicCopyBufferUINT64 = First + 1, OMSetDepthBounds = First + 2, SetSamplePositions = First + 3,
        ResolveSubresourceRegion = First + 4, SetViewInstanceMask = First + 5;

    public const int End = First + 6;
}

/// <summary>ID3D12GraphicsCommandList2 (d3d12.h), after ID3D12GraphicsCommandList1: 1 methods, slots 66..66.</summary>
internal static class ID3D12GraphicsCommandList2Slot
{
    private const int First = ID3D12GraphicsCommandList1Slot.End;

    public const int WriteBufferImmediate = First;

    public const int End = First + 1;
}

/// <summary>ID3D12GraphicsCommandList3 (d3d12.h), after ID3D12GraphicsCommandList2: 1 methods, slots 67..67.</summary>
internal static class ID3D12GraphicsCommandList3Slot
{
    private const int First = ID3D12GraphicsCommandList2Slot.End;

    public const int SetProtectedResourceSession = First;

    public const int End = First + 1;
}

/// <summary>ID3D12GraphicsCommandList4 (d3d12.h), after ID3D12GraphicsCommandList3: 9 methods, slots 68..76.</summary>
internal static class ID3D12GraphicsCommandList4Slot
{
    private const int First = ID3D12GraphicsCommandList3Slot.End;

    public const int BeginRenderPass = First, EndRenderPass = First + 1, InitializeMetaCommand = First + 2, ExecuteMetaCommand = First + 3,
        BuildRaytracingAccelerationStructure = First + 4, EmitRaytracingAccelerationStructurePostbuildInfo = First + 5, CopyRaytracingAccelerationStructure = First + 6, SetPipelineState1 = First + 7,
        DispatchRays = First + 8;

    public const int End = First + 9;
}

/// <summary>ID3D12GraphicsCommandList5 (d3d12.h), after ID3D12GraphicsCommandList4: 2 methods, slots 77..78.</summary>
internal static class ID3D12GraphicsCommandList5Slot
{
    private const int First = ID3D12GraphicsCommandList4Slot.End;

    public const int RSSetShadingRate = First, RSSetShadingRateImage = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12GraphicsCommandList6 (d3d12.h), after ID3D12GraphicsCommandList5: 1 methods, slots 79..79.</summary>
internal static class ID3D12GraphicsCommandList6Slot
{
    private const int First = ID3D12GraphicsCommandList5Slot.End;

    public const int DispatchMesh = First;

    public const int End = First + 1;
}

/// <summary>ID3D12GraphicsCommandList7 (d3d12.h), after ID3D12GraphicsCommandList6: 1 methods, slots 80..80.</summary>
internal static class ID3D12GraphicsCommandList7Slot
{
    private const int First = ID3D12GraphicsCommandList6Slot.End;

    public const int Barrier = First;

    public const int End = First + 1;
}

/// <summary>ID3D12CommandQueue (d3d12.h), after ID3D12Pageable: 11 methods, slots 8..18.</summary>
internal static class ID3D12CommandQueueSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int UpdateTileMappings = First, CopyTileMappings = First + 1, ExecuteCommandLists = First + 2, SetMarker = First + 3,
        BeginEvent = First + 4, EndEvent = First + 5, Signal = First + 6, Wait = First + 7,
        GetTimestampFrequency = First + 8, GetClockCalibration = First + 9, GetDesc = First + 10;

    public const int End = First + 11;
}

/// <summary>ID3D12Device (d3d12.h), after ID3D12Object: 37 methods, slots 7..43.</summary>
internal static class ID3D12DeviceSlot
{
    private const int First = ID3D12ObjectSlot.End;

    public const int GetNodeCount = First, CreateCommandQueue = First + 1, CreateCommandAllocator = First + 2, CreateGraphicsPipelineState = First + 3,
        CreateComputePipelineState = First + 4, CreateCommandList = First + 5, CheckFeatureSupport = First + 6, CreateDescriptorHeap = First + 7,
        GetDescriptorHandleIncrementSize = First + 8, CreateRootSignature = First + 9, CreateConstantBufferView = First + 10, CreateShaderResourceView = First + 11,
        CreateUnorderedAccessView = First + 12, CreateRenderTargetView = First + 13, CreateDepthStencilView = First + 14, CreateSampler = First + 15,
        CopyDescriptors = First + 16, CopyDescriptorsSimple = First + 17, GetResourceAllocationInfo = First + 18, GetCustomHeapProperties = First + 19,
        CreateCommittedResource = First + 20, CreateHeap = First + 21, CreatePlacedResource = First + 22, CreateReservedResource = First + 23,
        CreateSharedHandle = First + 24, OpenSharedHandle = First + 25, OpenSharedHandleByName = First + 26, MakeResident = First + 27,
        Evict = First + 28, CreateFence = First + 29, GetDeviceRemovedReason = First + 30, GetCopyableFootprints = First + 31,
        CreateQueryHeap = First + 32, SetStablePowerState = First + 33, CreateCommandSignature = First + 34, GetResourceTiling = First + 35,
        GetAdapterLuid = First + 36;

    public const int End = First + 37;
}

/// <summary>ID3D12Device1 (d3d12.h), after ID3D12Device: 3 methods, slots 44..46.</summary>
internal static class ID3D12Device1Slot
{
    private const int First = ID3D12DeviceSlot.End;

    public const int CreatePipelineLibrary = First, SetEventOnMultipleFenceCompletion = First + 1, SetResidencyPriority = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12Device2 (d3d12.h), after ID3D12Device1: 1 methods, slots 47..47.</summary>
internal static class ID3D12Device2Slot
{
    private const int First = ID3D12Device1Slot.End;

    public const int CreatePipelineState = First;

    public const int End = First + 1;
}

/// <summary>ID3D12Device3 (d3d12.h), after ID3D12Device2: 3 methods, slots 48..50.</summary>
internal static class ID3D12Device3Slot
{
    private const int First = ID3D12Device2Slot.End;

    public const int OpenExistingHeapFromAddress = First, OpenExistingHeapFromFileMapping = First + 1, EnqueueMakeResident = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12Device4 (d3d12.h), after ID3D12Device3: 6 methods, slots 51..56.</summary>
internal static class ID3D12Device4Slot
{
    private const int First = ID3D12Device3Slot.End;

    public const int CreateCommandList1 = First, CreateProtectedResourceSession = First + 1, CreateCommittedResource1 = First + 2, CreateHeap1 = First + 3,
        CreateReservedResource1 = First + 4, GetResourceAllocationInfo1 = First + 5;

    public const int End = First + 6;
}

/// <summary>ID3D12Device5 (d3d12.h), after ID3D12Device4: 8 methods, slots 57..64.</summary>
internal static class ID3D12Device5Slot
{
    private const int First = ID3D12Device4Slot.End;

    public const int CreateLifetimeTracker = First, RemoveDevice = First + 1, EnumerateMetaCommands = First + 2, EnumerateMetaCommandParameters = First + 3,
        CreateMetaCommand = First + 4, CreateStateObject = First + 5, GetRaytracingAccelerationStructurePrebuildInfo = First + 6, CheckDriverMatchingIdentifier = First + 7;

    public const int End = First + 8;
}

/// <summary>ID3D12Device6 (d3d12.h), after ID3D12Device5: 1 methods, slots 65..65.</summary>
internal static class ID3D12Device6Slot
{
    private const int First = ID3D12Device5Slot.End;

    public const int SetBackgroundProcessingMode = First;

    public const int End = First + 1;
}

/// <summary>ID3D12Device7 (d3d12.h), after ID3D12Device6: 2 methods, slots 66..67.</summary>
internal static class ID3D12Device7Slot
{
    private const int First = ID3D12Device6Slot.End;

    public const int AddToStateObject = First, CreateProtectedResourceSession1 = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12Device8 (d3d12.h), after ID3D12Device7: 5 methods, slots 68..72.</summary>
internal static class ID3D12Device8Slot
{
    private const int First = ID3D12Device7Slot.End;

    public const int GetResourceAllocationInfo2 = First, CreateCommittedResource2 = First + 1, CreatePlacedResource1 = First + 2, CreateSamplerFeedbackUnorderedAccessView = First + 3,
        GetCopyableFootprints1 = First + 4;

    public const int End = First + 5;
}

/// <summary>ID3D12Device9 (d3d12.h), after ID3D12Device8: 3 methods, slots 73..75.</summary>
internal static class ID3D12Device9Slot
{
    private const int First = ID3D12Device8Slot.End;

    public const int CreateShaderCacheSession = First, ShaderCacheControl = First + 1, CreateCommandQueue1 = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12Device10 (d3d12.h), after ID3D12Device9: 3 methods, slots 76..78.</summary>
internal static class ID3D12Device10Slot
{
    private const int First = ID3D12Device9Slot.End;

    public const int CreateCommittedResource3 = First, CreatePlacedResource2 = First + 1, CreateReservedResource2 = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12PipelineLibrary (d3d12.h), after ID3D12DeviceChild: 5 methods, slots 8..12.</summary>
internal static class ID3D12PipelineLibrarySlot
{
    private const int First = ID3D12DeviceChildSlot.End;

    public const int StorePipeline = First, LoadGraphicsPipeline = First + 1, LoadComputePipeline = First + 2, GetSerializedSize = First + 3,
        Serialize = First + 4;

    public const int End = First + 5;
}

/// <summary>ID3D12PipelineLibrary1 (d3d12.h), after ID3D12PipelineLibrary: 1 methods, slots 13..13.</summary>
internal static class ID3D12PipelineLibrary1Slot
{
    private const int First = ID3D12PipelineLibrarySlot.End;

    public const int LoadPipeline = First;

    public const int End = First + 1;
}

/// <summary>ID3D12StateObjectProperties (d3d12.h), after IUnknown: 4 methods, slots 3..6.</summary>
internal static class ID3D12StateObjectPropertiesSlot
{
    private const int First = IUnknownSlot.End;

    public const int GetShaderIdentifier = First, GetShaderStackSize = First + 1, GetPipelineStackSize = First + 2, SetPipelineStackSize = First + 3;

    public const int End = First + 4;
}

/// <summary>ID3D12DeviceRemovedExtendedDataSettings (d3d12.h), after IUnknown: 3 methods, slots 3..5.</summary>
internal static class ID3D12DeviceRemovedExtendedDataSettingsSlot
{
    private const int First = IUnknownSlot.End;

    public const int SetAutoBreadcrumbsEnablement = First, SetPageFaultEnablement = First + 1, SetWatsonDumpEnablement = First + 2;

    public const int End = First + 3;
}

/// <summary>ID3D12DeviceRemovedExtendedDataSettings1 (d3d12.h), after ID3D12DeviceRemovedExtendedDataSettings: 1 methods, slots 6..6.</summary>
internal static class ID3D12DeviceRemovedExtendedDataSettings1Slot
{
    private const int First = ID3D12DeviceRemovedExtendedDataSettingsSlot.End;

    public const int SetBreadcrumbContextEnablement = First;

    public const int End = First + 1;
}

/// <summary>ID3D12DeviceRemovedExtendedData (d3d12.h), after IUnknown: 2 methods, slots 3..4.</summary>
internal static class ID3D12DeviceRemovedExtendedDataSlot
{
    private const int First = IUnknownSlot.End;

    public const int GetAutoBreadcrumbsOutput = First, GetPageFaultAllocationOutput = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12DeviceRemovedExtendedData1 (d3d12.h), after ID3D12DeviceRemovedExtendedData: 2 methods, slots 5..6.</summary>
internal static class ID3D12DeviceRemovedExtendedData1Slot
{
    private const int First = ID3D12DeviceRemovedExtendedDataSlot.End;

    public const int GetAutoBreadcrumbsOutput1 = First, GetPageFaultAllocationOutput1 = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12DeviceRemovedExtendedData2 (d3d12.h), after ID3D12DeviceRemovedExtendedData1: 2 methods, slots 7..8.</summary>
internal static class ID3D12DeviceRemovedExtendedData2Slot
{
    private const int First = ID3D12DeviceRemovedExtendedData1Slot.End;

    public const int GetPageFaultAllocationOutput2 = First, GetDeviceState = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12SDKConfiguration (d3d12.h), after IUnknown: 1 methods, slots 3..3.</summary>
internal static class ID3D12SDKConfigurationSlot
{
    private const int First = IUnknownSlot.End;

    public const int SetSDKVersion = First;

    public const int End = First + 1;
}

/// <summary>ID3D12SDKConfiguration1 (d3d12.h), after ID3D12SDKConfiguration: 2 methods, slots 4..5.</summary>
internal static class ID3D12SDKConfiguration1Slot
{
    private const int First = ID3D12SDKConfigurationSlot.End;

    public const int CreateDeviceFactory = First, FreeUnusedSDKs = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12DeviceFactory (d3d12.h), after IUnknown: 7 methods, slots 3..9.</summary>
internal static class ID3D12DeviceFactorySlot
{
    private const int First = IUnknownSlot.End;

    public const int InitializeFromGlobalState = First, ApplyToGlobalState = First + 1, SetFlags = First + 2, GetFlags = First + 3,
        GetConfigurationInterface = First + 4, EnableExperimentalFeatures = First + 5, CreateDevice = First + 6;

    public const int End = First + 7;
}

/// <summary>ID3D12DeviceConfiguration (d3d12.h): the SDK version and flags a device runs with (Agility SDK runtimes).</summary>
internal static class ID3D12DeviceConfigurationSlot
{
    public const int GetDesc = IUnknownSlot.End, GetEnabledExperimentalFeatures = IUnknownSlot.End + 1, SerializeVersionedRootSignature = IUnknownSlot.End + 2,
        CreateVersionedRootSignatureDeserializer = IUnknownSlot.End + 3, End = IUnknownSlot.End + 4;
}

// ----- Direct3D 12 debug layer (d3d12sdklayers.h) -----

/// <summary>ID3D12Debug (d3d12sdklayers.h), after IUnknown: 1 methods, slots 3..3.</summary>
internal static class ID3D12DebugSlot
{
    private const int First = IUnknownSlot.End;

    public const int EnableDebugLayer = First;

    public const int End = First + 1;
}

/// <summary>ID3D12Debug1 (d3d12sdklayers.h), after IUnknown: 3 methods, slots 3..5.</summary>
internal static class ID3D12Debug1Slot
{
    private const int First = IUnknownSlot.End;

    public const int EnableDebugLayer = First, SetEnableGPUBasedValidation = First + 1, SetEnableSynchronizedCommandQueueValidation = First + 2;

    public const int End = First + 3;
}

// ----- Direct3D 12 Video (d3d12video.h): the native decode path -----

/// <summary>ID3D12VideoDevice (d3d12video.h), after IUnknown: 4 methods, slots 3..6.</summary>
internal static class ID3D12VideoDeviceSlot
{
    private const int First = IUnknownSlot.End;

    public const int CheckFeatureSupport = First, CreateVideoDecoder = First + 1, CreateVideoDecoderHeap = First + 2, CreateVideoProcessor = First + 3;

    public const int End = First + 4;
}

/// <summary>ID3D12VideoDevice1 (d3d12video.h), after ID3D12VideoDevice: 2 methods, slots 7..8.</summary>
internal static class ID3D12VideoDevice1Slot
{
    private const int First = ID3D12VideoDeviceSlot.End;

    public const int CreateVideoMotionEstimator = First, CreateVideoMotionVectorHeap = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D12VideoDecoder (d3d12video.h), after ID3D12Pageable: 1 methods, slots 8..8.</summary>
internal static class ID3D12VideoDecoderSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int GetDesc = First;

    public const int End = First + 1;
}

/// <summary>ID3D12VideoDecoderHeap (d3d12video.h), after ID3D12Pageable: 1 methods, slots 8..8.</summary>
internal static class ID3D12VideoDecoderHeapSlot
{
    private const int First = ID3D12PageableSlot.End;

    public const int GetDesc = First;

    public const int End = First + 1;
}

/// <summary>ID3D12VideoDecodeCommandList (d3d12video.h), after ID3D12CommandList: 14 methods, slots 9..22.</summary>
internal static class ID3D12VideoDecodeCommandListSlot
{
    private const int First = ID3D12CommandListSlot.End;

    public const int Close = First, Reset = First + 1, ClearState = First + 2, ResourceBarrier = First + 3,
        DiscardResource = First + 4, BeginQuery = First + 5, EndQuery = First + 6, ResolveQueryData = First + 7,
        SetPredication = First + 8, SetMarker = First + 9, BeginEvent = First + 10, EndEvent = First + 11,
        DecodeFrame = First + 12, WriteBufferImmediate = First + 13;

    public const int End = First + 14;
}

/// <summary>ID3D12VideoDecodeCommandList1 (d3d12video.h), after ID3D12VideoDecodeCommandList: 1 methods, slots 23..23.</summary>
internal static class ID3D12VideoDecodeCommandList1Slot
{
    private const int First = ID3D12VideoDecodeCommandListSlot.End;

    public const int DecodeFrame1 = First;

    public const int End = First + 1;
}

// ----- DXGI 1.2 to 1.5 additions the D3D12 device and its flip-model swap chain use -----

/// <summary>IDXGIFactory3 (dxgi1_3.h), after IDXGIFactory2: 1 methods, slots 25..25.</summary>
internal static class IDXGIFactory3Slot
{
    private const int First = IDXGIFactory2Slot.End;

    public const int GetCreationFlags = First;

    public const int End = First + 1;
}

/// <summary>IDXGIFactory4 (dxgi1_4.h), after IDXGIFactory3: 2 methods, slots 26..27.</summary>
internal static class IDXGIFactory4Slot
{
    private const int First = IDXGIFactory3Slot.End;

    public const int EnumAdapterByLuid = First, EnumWarpAdapter = First + 1;

    public const int End = First + 2;
}

/// <summary>IDXGIFactory5 (dxgi1_5.h), after IDXGIFactory4: 1 methods, slots 28..28.</summary>
internal static class IDXGIFactory5Slot
{
    private const int First = IDXGIFactory4Slot.End;

    public const int CheckFeatureSupport = First;

    public const int End = First + 1;
}

/// <summary>IDXGISwapChain1 (dxgi1_2.h), after IDXGISwapChain: 11 methods, slots 18..28.</summary>
internal static class IDXGISwapChain1Slot
{
    private const int First = IDXGISwapChainSlot.End;

    public const int GetDesc1 = First, GetFullscreenDesc = First + 1, GetHwnd = First + 2, GetCoreWindow = First + 3,
        Present1 = First + 4, IsTemporaryMonoSupported = First + 5, GetRestrictToOutput = First + 6, SetBackgroundColor = First + 7,
        GetBackgroundColor = First + 8, SetRotation = First + 9, GetRotation = First + 10;

    public const int End = First + 11;
}

/// <summary>IDXGISwapChain3 (dxgi1_4.h), after IDXGISwapChain2: 4 methods, slots 36..39.</summary>
internal static class IDXGISwapChain3Slot
{
    private const int First = IDXGISwapChain2Slot.End;

    public const int GetCurrentBackBufferIndex = First, CheckColorSpaceSupport = First + 1, SetColorSpace1 = First + 2, ResizeBuffers1 = First + 3;

    public const int End = First + 4;
}

// ----- Direct3D 11.3/11.4 shared-fence interop (the editor opens the D3D12 worker's shared fence) -----

/// <summary>ID3D11Device5 (d3d11_4.h), after ID3D11Device4: 2 methods, slots 67..68.</summary>
internal static class ID3D11Device5Slot
{
    private const int First = ID3D11DeviceSlot.End + 24; // ID3D11Device1 (7), Device2 (4), Device3 (11), Device4 (2)

    public const int OpenSharedFence = First, CreateFence = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D11DeviceContext4 (d3d11_4.h), after ID3D11DeviceContext3: 2 methods, slots 147..148.</summary>
internal static class ID3D11DeviceContext4Slot
{
    private const int First = ID3D11DeviceChildSlot.End + 140; // ID3D11DeviceContext (108), Context1 (19), Context2 (10), Context3 (3)

    public const int Signal = First, Wait = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D11Fence (d3d11_3.h), after ID3D11DeviceChild: 3 methods, slots 7..9.</summary>
internal static class ID3D11FenceSlot
{
    private const int First = ID3D11DeviceChildSlot.End;

    public const int CreateSharedHandle = First, GetCompletedValue = First + 1, SetEventOnCompletion = First + 2;

    public const int End = First + 3;
}

// ----- Compile-time checks against the SDK headers -----

/// <summary>
/// Every table above against the vtable size (and key slots) of its interface in the SDK headers (d3d12.h of Agility SDK 1.620,
/// d3d12video.h, d3d12sdklayers.h, dxgi1_2.h-dxgi1_6.h and d3d11_3.h/d3d11_4.h of Windows SDK 10.0.26100): a miscounted base fails the
/// build here (CS0020, division by constant zero) instead of calling the wrong method at run time.
/// </summary>
internal static class ComSlotChecks
{
    public const bool TablesMatchHeaders =
        ID3D12ObjectSlot.End == 7 &&
        ID3D12DeviceChildSlot.End == 8 &&
        ID3D12PageableSlot.End == 8 &&
        ID3D12HeapSlot.End == 9 &&
        ID3D12ResourceSlot.End == 15 &&
        ID3D12CommandAllocatorSlot.End == 9 &&
        ID3D12FenceSlot.End == 11 &&
        ID3D12Fence1Slot.End == 12 &&
        ID3D12PipelineStateSlot.End == 9 &&
        ID3D12DescriptorHeapSlot.End == 11 &&
        ID3D12CommandListSlot.End == 9 &&
        ID3D12GraphicsCommandListSlot.End == 60 &&
        ID3D12GraphicsCommandList1Slot.End == 66 &&
        ID3D12GraphicsCommandList2Slot.End == 67 &&
        ID3D12GraphicsCommandList3Slot.End == 68 &&
        ID3D12GraphicsCommandList4Slot.End == 77 &&
        ID3D12GraphicsCommandList5Slot.End == 79 &&
        ID3D12GraphicsCommandList6Slot.End == 80 &&
        ID3D12GraphicsCommandList7Slot.End == 81 &&
        ID3D12CommandQueueSlot.End == 19 &&
        ID3D12DeviceSlot.End == 44 &&
        ID3D12Device1Slot.End == 47 &&
        ID3D12Device2Slot.End == 48 &&
        ID3D12Device3Slot.End == 51 &&
        ID3D12Device4Slot.End == 57 &&
        ID3D12Device5Slot.End == 65 &&
        ID3D12Device6Slot.End == 66 &&
        ID3D12Device7Slot.End == 68 &&
        ID3D12Device8Slot.End == 73 &&
        ID3D12Device9Slot.End == 76 &&
        ID3D12Device10Slot.End == 79 &&
        ID3D12PipelineLibrarySlot.End == 13 &&
        ID3D12PipelineLibrary1Slot.End == 14 &&
        ID3D12StateObjectPropertiesSlot.End == 7 &&
        ID3D12DeviceRemovedExtendedDataSettingsSlot.End == 6 &&
        ID3D12DeviceRemovedExtendedDataSettings1Slot.End == 7 &&
        ID3D12DeviceRemovedExtendedDataSlot.End == 5 &&
        ID3D12DeviceRemovedExtendedData1Slot.End == 7 &&
        ID3D12DeviceRemovedExtendedData2Slot.End == 9 &&
        ID3D12SDKConfigurationSlot.End == 4 &&
        ID3D12SDKConfiguration1Slot.End == 6 &&
        ID3D12DeviceFactorySlot.End == 10 &&
        ID3D12DeviceConfigurationSlot.End == 7 &&
        ID3D12DebugSlot.End == 4 &&
        ID3D12Debug1Slot.End == 6 &&
        ID3D12VideoDeviceSlot.End == 7 &&
        ID3D12VideoDevice1Slot.End == 9 &&
        ID3D12VideoDecoderSlot.End == 9 &&
        ID3D12VideoDecoderHeapSlot.End == 9 &&
        ID3D12VideoDecodeCommandListSlot.End == 23 &&
        ID3D12VideoDecodeCommandList1Slot.End == 24 &&
        IDXGIFactory3Slot.End == 26 &&
        IDXGIFactory4Slot.End == 28 &&
        IDXGIFactory5Slot.End == 29 &&
        IDXGISwapChain1Slot.End == 29 &&
        IDXGISwapChain3Slot.End == 40 &&
        ID3D11Device5Slot.End == 69 &&
        ID3D11DeviceContext4Slot.End == 149 &&
        ID3D11FenceSlot.End == 10 &&
        IDXGIFactory6Slot.EnumAdapterByGpuPreference == 29 &&
        IDXGISwapChain2Slot.SetMaximumFrameLatency == 31 &&
        IDXGISwapChain2Slot.GetFrameLatencyWaitableObject == 33 &&
        IDXGISwapChain2Slot.End == 36 &&
        IDXGIAdapter3Slot.QueryVideoMemoryInfo == 14 &&
        IDXGIAdapter3Slot.End == 18 &&
        ID3D11DeviceSlot.End == 43 &&
        ID3D12DeviceSlot.CreateCommittedResource == 27 &&
        ID3D12DeviceSlot.CreateFence == 36 &&
        ID3D12DeviceSlot.GetAdapterLuid == 43 &&
        ID3D12CommandQueueSlot.ExecuteCommandLists == 10 &&
        ID3D12CommandQueueSlot.Signal == 14 &&
        ID3D12ResourceSlot.Map == 8 &&
        ID3D12ResourceSlot.GetGPUVirtualAddress == 11 &&
        ID3D12DescriptorHeapSlot.GetCPUDescriptorHandleForHeapStart == 9 &&
        ID3D12GraphicsCommandList7Slot.Barrier == 80 &&
        ID3D11DeviceContext4Slot.Wait == 148 &&
        ID3D11Device5Slot.OpenSharedFence == 67;

    public const int Verified = 1 / (TablesMatchHeaders ? 1 : 0);
}

/// <summary>IDStorageFactory (dstorage.h), after IUnknown.</summary>
internal static class IDStorageFactorySlot
{
    public const int CreateQueue = IUnknownSlot.End, OpenFile = IUnknownSlot.End + 1, CreateStatusArray = IUnknownSlot.End + 2, SetDebugFlags = IUnknownSlot.End + 3,
        SetStagingBufferSize = IUnknownSlot.End + 4;
}

/// <summary>IDStorageQueue (dstorage.h) after IUnknown, then IDStorageQueue1's EnqueueSetEvent and IDStorageQueue2's GetCompressionSupport.</summary>
internal static class IDStorageQueueSlot
{
    public const int EnqueueRequest = IUnknownSlot.End, EnqueueStatus = IUnknownSlot.End + 1, EnqueueSignal = IUnknownSlot.End + 2, Submit = IUnknownSlot.End + 3,
        CancelRequestsWithTag = IUnknownSlot.End + 4, Close = IUnknownSlot.End + 5, GetErrorEvent = IUnknownSlot.End + 6, RetrieveErrorRecord = IUnknownSlot.End + 7,
        Query = IUnknownSlot.End + 8, EnqueueSetEvent = IUnknownSlot.End + 9, GetCompressionSupport = IUnknownSlot.End + 10;
}

/// <summary>IDStorageStatusArray (dstorage.h), after IUnknown.</summary>
internal static class IDStorageStatusArraySlot
{
    public const int IsComplete = IUnknownSlot.End, GetHResult = IUnknownSlot.End + 1;
}

/// <summary>IDStorageFile (dstorage.h), after IUnknown.</summary>
internal static class IDStorageFileSlot
{
    public const int Close = IUnknownSlot.End, GetFileInformation = IUnknownSlot.End + 1;
}

/// <summary>IDStorageCompressionCodec (dstorage.h), after IUnknown.</summary>
internal static class IDStorageCompressionCodecSlot
{
    public const int CompressBuffer = IUnknownSlot.End, DecompressBuffer = IUnknownSlot.End + 1, CompressBufferBound = IUnknownSlot.End + 2;
}
