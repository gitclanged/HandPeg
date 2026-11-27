using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Native;

// ----- Hand-rolled COM -----
//
// DXGI, D3D11, D3D12 and Media Foundation are called through raw vtables: a COM pointer's first field is its method table and each method
// sits at its declaration-order slot (IUnknown 0-2, then base interfaces, then the interface's own; verified against
// Windows.Win32.winmd). No NuGet, generated wrappers or reflection; no allocation.

/// <summary>A failed HRESULT from the graphics or media stack, tagged with the failing operation.</summary>
public sealed class GpuException(int hresult, string what) : Exception(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{what} failed (0x{hresult:X8})"))
{
    public int Code { get; } = hresult;

    /// <summary>Device removed, reset, hung or driver internal error (TDR): the device is gone and the worker restarts.</summary>
    public bool IsDeviceLost => Com.IsDeviceLost(Code);
}

internal static unsafe partial class Com
{
    public const int DeviceRemoved = unchecked((int)0x887A0005);
    public const int DeviceHung = unchecked((int)0x887A0006);
    public const int DeviceReset = unchecked((int)0x887A0007);
    public const int DriverInternalError = unchecked((int)0x887A0020);
    public const int WasStillDrawing = unchecked((int)0x887A000A);
    public const int WaitTimeout = 0x102;
    public const int SFalse = 1;
    public const int NoInterface = unchecked((int)0x80004002);
    public const int InvalidArgument = unchecked((int)0x80070057);
    public const int OutOfMemory = unchecked((int)0x8007000E);
    public const int Unsupported = unchecked((int)0x887A0004);

    /// <summary>D3D12_ERROR_ADAPTER_NOT_FOUND: a cached pipeline library or state was made on another adapter.</summary>
    public const int D3D12AdapterNotFound = unchecked((int)0x887E0001);

    /// <summary>D3D12_ERROR_DRIVER_VERSION_MISMATCH: a cached pipeline library or state was made by another driver (rebuild it).</summary>
    public const int D3D12DriverVersionMismatch = unchecked((int)0x887E0002);

    /// <summary>D3D12_ERROR_INVALID_REDIST: the Agility SDK beside the program is not one this Windows can load.</summary>
    public const int D3D12InvalidRedist = unchecked((int)0x887E0003);

    /// <summary>DXGI_ERROR_ALREADY_EXISTS (ID3D12PipelineLibrary::StorePipeline of a name already stored).</summary>
    public const int AlreadyExists = unchecked((int)0x887A0036);

    public static bool IsDeviceLost(int hresult) => hresult is DeviceRemoved or DeviceHung or DeviceReset or DriverInternalError;

    public static void Check(int hresult, string what)
    {
        if (hresult < 0)
            throw new GpuException(hresult, what);
    }

    /// <summary>The vtable of a COM pointer.</summary>
    public static void** Table(nint instance) => *(void***)instance;

    public static void Release(ref nint instance)
    {
        if (instance != 0)
        {
            ((delegate* unmanaged<nint, uint>)Table(instance)[2])(instance);
            instance = 0;
        }
    }

    public static void AddRef(nint instance)
    {
        if (instance != 0)
            ((delegate* unmanaged<nint, uint>)Table(instance)[1])(instance);
    }

    /// <summary>QueryInterface; 0 when the object does not have that interface.</summary>
    public static nint Query(nint instance, in Guid interfaceId)
    {
        if (instance == 0)
            return 0;
        nint result = 0;
        fixed (Guid* id = &interfaceId)
        {
            var hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)Table(instance)[0])(instance, id, &result);
            return hr < 0 ? 0 : result;
        }
    }

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint memory);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint coInit);

    public const uint CoInitMultithreaded = 0;
}

/// <summary>The interface ids used (Windows.Win32.winmd).</summary>
internal static class Iid
{
    public static readonly Guid DxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    public static readonly Guid DxgiFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    public static readonly Guid DxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    public static readonly Guid DxgiAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");
    public static readonly Guid DxgiFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    public static readonly Guid DxgiSwapChain1 = new("790a45f7-0d42-4876-983a-0a55cfe6f4aa");
    public static readonly Guid DxgiSwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");
    public static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    public static readonly Guid DxgiResource1 = new("30961379-4609-4a41-998e-54fe567ee0c1");
    public static readonly Guid DxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");
    public static readonly Guid D3D11Device1 = new("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686");
    public static readonly Guid D3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid D3D11Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    public static readonly Guid D3D11VideoDevice = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    public static readonly Guid MfDxgiBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    public static readonly Guid Mf2DBuffer = new("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");

    // DXGI 1.3-1.4 and the D3D11.3/11.4 shared-fence interop (the editor waits on the D3D12 worker's shared fence).
    public static readonly Guid DxgiFactory4 = new("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
    public static readonly Guid DxgiSwapChain3 = new("94d99bdb-f1f8-4ab0-b236-7da0170edab1");
    public static readonly Guid D3D11Device5 = new("8ffde202-a0e7-45df-9e01-e837801b5ea0");
    public static readonly Guid D3D11DeviceContext4 = new("917600da-f58c-4c33-98d8-3e15b390fa24");
    public static readonly Guid D3D11Fence = new("affde9d1-1df7-4bb7-8a34-0f46251dab80");

    // Direct3D 12 (d3d12.h, d3d12sdklayers.h, d3d12video.h of Agility SDK 1.620).
    public static readonly Guid D3D12Device = new("189819f1-1db6-4b57-be54-1821339b85f7");
    public static readonly Guid D3D12Device1 = new("77acce80-638e-4e65-8895-c1f23386863e");
    public static readonly Guid D3D12Device2 = new("30baa41e-b15b-475c-a0bb-1af5c5b64328");
    public static readonly Guid D3D12Device3 = new("81dadc15-2bad-4392-93c5-101345c4aa98");
    public static readonly Guid D3D12Device4 = new("e865df17-a9ee-46f9-a463-3098315aa2e5");
    public static readonly Guid D3D12Device5 = new("8b4f173b-2fea-4b80-8f58-4307191ab95d");
    public static readonly Guid D3D12Device6 = new("c70b221b-40e4-4a17-89af-025a0727a6dc");
    public static readonly Guid D3D12Device7 = new("5c014b53-68a1-4b9b-8bd1-dd6046b9358b");
    public static readonly Guid D3D12Device8 = new("9218e6bb-f944-4f7e-a75c-b1b2c7b701f3");
    public static readonly Guid D3D12Device9 = new("4c80e962-f032-4f60-bc9e-ebc2cfa1d83c");
    public static readonly Guid D3D12Device10 = new("517f8718-aa66-49f9-b02b-a7ab89c06031");
    public static readonly Guid D3D12CommandQueue = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
    public static readonly Guid D3D12CommandAllocator = new("6102dee4-af59-4b09-b999-b44d73f09b24");
    public static readonly Guid D3D12GraphicsCommandList = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
    public static readonly Guid D3D12GraphicsCommandList4 = new("8754318e-d3a9-4541-98cf-645b50dc4874");
    public static readonly Guid D3D12GraphicsCommandList7 = new("dd171223-8b61-4769-90e3-160ccde4e2c1");
    public static readonly Guid D3D12Fence = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
    public static readonly Guid D3D12Fence1 = new("433685fe-e22b-4ca0-a8db-b5b4f4dd0e4a");
    public static readonly Guid D3D12Resource = new("696442be-a72e-4059-bc79-5b5c98040fad");
    public static readonly Guid D3D12Heap = new("6b3b2502-6e51-45b3-90ee-9884265e8df3");
    public static readonly Guid D3D12DescriptorHeap = new("8efb471d-616c-4f49-90f7-127bb763fa51");
    public static readonly Guid D3D12RootSignature = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
    public static readonly Guid D3D12PipelineState = new("765a30f3-f624-4c6f-a828-ace948622445");
    public static readonly Guid D3D12PipelineLibrary = new("c64226a8-9201-46af-b4cc-53fb9ff7414f");
    public static readonly Guid D3D12PipelineLibrary1 = new("80eabf42-2568-4e5e-bd82-c37f86961dc3");
    public static readonly Guid D3D12QueryHeap = new("0d9658ae-ed45-469e-a61d-970ec583cab4");
    public static readonly Guid D3D12CommandSignature = new("c36a797c-ec80-4f0a-8985-a7b2475082d1");
    public static readonly Guid D3D12StateObject = new("47016943-fca8-4594-93ea-af258b55346d");
    public static readonly Guid D3D12StateObjectProperties = new("de5fa827-9bf9-4f26-89ff-d7f56fde3860");
    public static readonly Guid D3D12DredSettings = new("82bc481c-6b9b-4030-aedb-7ee3d1df1e63");
    public static readonly Guid D3D12DredSettings1 = new("dbd5ae51-3317-4f0a-adf9-1d7cedcaae0b");
    public static readonly Guid D3D12Dred = new("98931d33-5ae8-4791-aa3c-1a73a2934e71");
    public static readonly Guid D3D12Dred1 = new("9727a022-cf1d-4dda-9eba-effa653fc506");
    public static readonly Guid D3D12Dred2 = new("67fc5816-e4ca-4915-bf18-42541272da54");
    public static readonly Guid D3D12SdkConfiguration = new("e9eb5314-33aa-42b2-a718-d77f58b1f1c7");
    public static readonly Guid D3D12SdkConfiguration1 = new("8aaf9303-ad25-48b9-9a57-d9c37e009d9f");
    public static readonly Guid D3D12DeviceFactory = new("61f307d3-d34e-4e7c-8374-3ba4de23cccb");
    public static readonly Guid D3D12DeviceConfiguration = new("78dbf87b-f766-422b-a61c-c8c446bdb9ad");
    public static readonly Guid D3D12Debug = new("344488b7-6846-474b-b989-f027448245e0");
    public static readonly Guid D3D12Debug1 = new("affaa4ca-63fe-4d8e-b8ad-159000af4304");
    public static readonly Guid D3D12VideoDevice = new("1f052807-0b46-4acc-8a89-364f793718a4");
    public static readonly Guid D3D12VideoDecodeCommandList = new("3b60536e-ad29-4e64-a269-f853837e5e53");
    public static readonly Guid D3D12VideoDecoder = new("c59b6bdc-7720-4074-a136-17a156037470");
    public static readonly Guid D3D12VideoDecoderHeap = new("0946b7c9-ebf6-4047-bb73-8683e27dbb1f");
}

/// <summary>The class ids D3D12GetInterface and D3D12GetDebugInterface take (d3d12.h).</summary>
internal static class Clsid
{
    public static readonly Guid D3D12Debug = new("f2352aeb-dd84-49fe-b97b-a9dcfdcc1b4f");
    public static readonly Guid D3D12SdkConfiguration = new("7cda6aca-a03e-49c8-9458-0334d20e07ce");
    public static readonly Guid D3D12DeviceFactory = new("114863bf-c386-4aee-b39d-8f0bbb062955");
    public static readonly Guid D3D12DeviceRemovedExtendedData = new("4a75bbc4-9ff4-4ad8-9f18-abae84dc5ff2");
}
