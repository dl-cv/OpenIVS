using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DlcvDemo
{
    /// <summary>
    /// 读取本程序占用的显存和显卡总显存，供「获取模型信息」显示。
    /// </summary>
    internal static class CudaMemoryInfo
    {
        private const int NvmlSuccess = 0;
        private const int CudaSuccess = 0;
        private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
        private const uint DxgiAdapterFlagSoftware = 2;
        private const uint DxgiMemorySegmentGroupLocal = 0;
        private const uint MaxAdapterCount = 64;
        private const int FactoryEnumAdapters1Slot = 12;
        private const int AdapterGetDesc1Slot = 10;
        private const int AdapterQueryVideoMemoryInfoSlot = 14;
        private const double BytesPerMegabyte = 1024.0 * 1024.0;

        private static readonly Guid IidDxgiFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static readonly Guid IidDxgiAdapter3 = new Guid("645967A4-1392-4310-A798-8053CE3E93FD");

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

        [DllImport("nvcuda.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
        private static extern int cuInit(uint flags);

        [DllImport("nvcuda.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
        private static extern int cuDeviceGet(out int device, int ordinal);

        [DllImport("nvcuda.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
        private static extern int cuDeviceGetLuid(byte[] luid, out uint deviceNodeMask, int device);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr adapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 desc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryVideoMemoryInfoDelegate(
            IntPtr adapter,
            uint nodeIndex,
            uint memorySegmentGroup,
            out DxgiQueryVideoMemoryInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiAdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public Luid AdapterLuid;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DxgiQueryVideoMemoryInfo
        {
            public ulong Budget;
            public ulong CurrentUsage;
            public ulong AvailableForReservation;
            public ulong CurrentReservation;
        }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int nvmlInit_v2();

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int nvmlShutdown();

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlMemory
        {
            public ulong Total;
            public ulong Free;
            public ulong Used;
        }

        internal static string Describe(uint deviceIndex)
        {
            ulong usedBytes;
            if (!TryGetProcessUsedBytes(deviceIndex, out usedBytes))
            {
                return I18n.T("CUDA 显存: 不可用");
            }

            ulong totalBytes;
            if (TryGetDeviceTotalBytes(deviceIndex, out totalBytes))
            {
                return string.Format(
                    I18n.T("CUDA 显存: 本程序 {0} / 共 {1}"),
                    FormatSize(usedBytes),
                    FormatSize(totalBytes));
            }

            return string.Format(I18n.T("CUDA 显存: 本程序 {0}"), FormatSize(usedBytes));
        }

        // WDDM 下 NVML 返回的进程显存不可用，改用 DXGI IDXGIAdapter3.QueryVideoMemoryInfo 读取当前进程本地显存占用，
        // 避免经 PerformanceCounter 走注册表 HKEY_PERFORMANCE_DATA 触发第三方钩子导致的访问冲突闪退。
        private static bool TryGetProcessUsedBytes(uint deviceIndex, out ulong usedBytes)
        {
            usedBytes = 0;
            Luid targetLuid;
            uint targetNodeIndex;
            bool matchTargetLuid = TryGetCudaDeviceLuid(deviceIndex, out targetLuid, out targetNodeIndex);

            IntPtr factoryPtr = IntPtr.Zero;
            try
            {
                Guid factoryIid = IidDxgiFactory1;
                if (CreateDXGIFactory1(ref factoryIid, out factoryPtr) < 0 || factoryPtr == IntPtr.Zero)
                {
                    return false;
                }

                EnumAdapters1Delegate enumAdapters1 = GetVtableDelegate<EnumAdapters1Delegate>(
                    factoryPtr,
                    FactoryEnumAdapters1Slot);
                bool queriedAnyAdapter = false;
                bool enumerationFinished = false;
                for (uint index = 0; index < MaxAdapterCount; index++)
                {
                    IntPtr adapterPtr = IntPtr.Zero;
                    int hr = enumAdapters1(factoryPtr, index, out adapterPtr);
                    if (hr == DxgiErrorNotFound)
                    {
                        enumerationFinished = true;
                        break;
                    }
                    if (hr < 0 || adapterPtr == IntPtr.Zero)
                    {
                        return false;
                    }

                    try
                    {
                        GetDesc1Delegate getDesc1 = GetVtableDelegate<GetDesc1Delegate>(
                            adapterPtr,
                            AdapterGetDesc1Slot);
                        DxgiAdapterDesc1 desc;
                        if (getDesc1(adapterPtr, out desc) < 0)
                        {
                            return false;
                        }
                        if ((desc.Flags & DxgiAdapterFlagSoftware) != 0)
                        {
                            continue;
                        }

                        if (matchTargetLuid
                            && (desc.AdapterLuid.LowPart != targetLuid.LowPart
                                || desc.AdapterLuid.HighPart != targetLuid.HighPart))
                        {
                            continue;
                        }

                        ulong adapterUsage;
                        if (!TryQueryAdapterLocalUsage(
                            adapterPtr,
                            matchTargetLuid ? targetNodeIndex : 0u,
                            out adapterUsage))
                        {
                            return false;
                        }

                        if (matchTargetLuid)
                        {
                            usedBytes = adapterUsage;
                            return true;
                        }

                        queriedAnyAdapter = true;
                        usedBytes = ulong.MaxValue - usedBytes < adapterUsage
                            ? ulong.MaxValue
                            : usedBytes + adapterUsage;
                    }
                    finally
                    {
                        Marshal.Release(adapterPtr);
                    }
                }

                return !matchTargetLuid && enumerationFinished && queriedAnyAdapter;
            }
            catch (Exception)
            {
                // DXGI 不可用时只影响显存显示，不影响模型信息本身。
                return false;
            }
            finally
            {
                if (factoryPtr != IntPtr.Zero)
                {
                    Marshal.Release(factoryPtr);
                }
            }
        }

        private static bool TryQueryAdapterLocalUsage(IntPtr adapterPtr, uint nodeIndex, out ulong usedBytes)
        {
            usedBytes = 0;
            IntPtr adapter3Ptr = IntPtr.Zero;
            Guid adapter3Iid = IidDxgiAdapter3;
            if (Marshal.QueryInterface(adapterPtr, ref adapter3Iid, out adapter3Ptr) < 0
                || adapter3Ptr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                QueryVideoMemoryInfoDelegate queryVideoMemoryInfo =
                    GetVtableDelegate<QueryVideoMemoryInfoDelegate>(
                        adapter3Ptr,
                        AdapterQueryVideoMemoryInfoSlot);
                DxgiQueryVideoMemoryInfo memInfo;
                if (queryVideoMemoryInfo(adapter3Ptr, nodeIndex, DxgiMemorySegmentGroupLocal, out memInfo) < 0)
                {
                    return false;
                }
                usedBytes = memInfo.CurrentUsage;
                return true;
            }
            finally
            {
                Marshal.Release(adapter3Ptr);
            }
        }

        private static bool TryGetCudaDeviceLuid(uint deviceIndex, out Luid luid, out uint nodeIndex)
        {
            luid = default(Luid);
            nodeIndex = 0;
            if (deviceIndex > int.MaxValue)
            {
                return false;
            }

            try
            {
                int cudaDevice;
                if (cuInit(0) != CudaSuccess || cuDeviceGet(out cudaDevice, (int)deviceIndex) != CudaSuccess)
                {
                    return false;
                }

                byte[] luidBytes = new byte[8];
                uint nodeMask;
                if (cuDeviceGetLuid(luidBytes, out nodeMask, cudaDevice) != CudaSuccess)
                {
                    return false;
                }

                luid.LowPart = BitConverter.ToUInt32(luidBytes, 0);
                luid.HighPart = BitConverter.ToInt32(luidBytes, 4);
                nodeIndex = GetNodeIndexFromMask(nodeMask);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static uint GetNodeIndexFromMask(uint nodeMask)
        {
            if (nodeMask == 0)
            {
                return 0;
            }
            uint index = 0;
            while ((nodeMask & 1u) == 0u)
            {
                nodeMask >>= 1;
                index++;
            }
            return index;
        }

        private static TDelegate GetVtableDelegate<TDelegate>(IntPtr comObject, int slotIndex)
            where TDelegate : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObject);
            if (vtable == IntPtr.Zero)
            {
                throw new InvalidOperationException("DXGI COM vtable pointer is null.");
            }
            IntPtr methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
            if (methodPtr == IntPtr.Zero)
            {
                throw new InvalidOperationException("DXGI COM method pointer is null.");
            }
            return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
        }

        private static bool TryGetDeviceTotalBytes(uint deviceIndex, out ulong totalBytes)
        {
            totalBytes = 0;
            bool initialized = false;
            try
            {
                if (nvmlInit_v2() != NvmlSuccess)
                {
                    return false;
                }
                initialized = true;

                IntPtr device;
                NvmlMemory memory;
                if (nvmlDeviceGetHandleByIndex_v2(deviceIndex, out device) != NvmlSuccess
                    || nvmlDeviceGetMemoryInfo(device, out memory) != NvmlSuccess)
                {
                    return false;
                }
                totalBytes = memory.Total;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (initialized)
                {
                    try
                    {
                        nvmlShutdown();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        internal static string FormatSize(ulong bytes)
        {
            double megabytes = Math.Round(bytes / BytesPerMegabyte, 2);
            if (megabytes < 1024.0)
            {
                return megabytes.ToString("F2", CultureInfo.InvariantCulture) + " MB";
            }
            return (megabytes / 1024.0).ToString("F2", CultureInfo.InvariantCulture) + " GB";
        }
    }
}
