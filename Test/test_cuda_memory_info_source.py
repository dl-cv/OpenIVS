import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


class CudaMemoryInfoSourceTest(unittest.TestCase):
    def test_csharp_demos_use_dxgi_with_verified_abi_instead_of_performance_counters(self):
        sources = {}
        for rel_path in (
            Path("DlcvDemo") / "CudaMemoryInfo.cs",
            Path("DlcvDemo2") / "CudaMemoryInfo.cs",
        ):
            source = (ROOT / rel_path).read_text(encoding="utf-8-sig")
            sources[rel_path.as_posix()] = source

            for forbidden in (
                "using System.Diagnostics;",
                "PerformanceCounterCategory",
                "PerformanceCounter(",
                "GPU Process Memory",
                "Dedicated Usage",
            ):
                self.assertNotIn(
                    forbidden,
                    source,
                    f"{rel_path} 不应再依赖性能计数器 {forbidden}",
                )

            for required in (
                "private const int DxgiErrorNotFound = unchecked((int)0x887A0002);",
                "private const uint DxgiAdapterFlagSoftware = 2;",
                "private const uint DxgiMemorySegmentGroupLocal = 0;",
                "private const uint MaxAdapterCount = 64;",
                "private const int FactoryEnumAdapters1Slot = 12;",
                "private const int AdapterGetDesc1Slot = 10;",
                "private const int AdapterQueryVideoMemoryInfoSlot = 14;",
                'new Guid("770aae78-f26f-4dba-a829-253c83d1b387")',
                'new Guid("645967A4-1392-4310-A798-8053CE3E93FD")',
                '[DllImport("dxgi.dll", ExactSpelling = true)]',
                '[DllImport("nvcuda.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]',
                "cuDeviceGetLuid",
                "[UnmanagedFunctionPointer(CallingConvention.StdCall)]",
                "[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]",
                "[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]",
                "public UIntPtr DedicatedVideoMemory;",
                "public Luid AdapterLuid;",
                "public ulong CurrentUsage;",
                "usedBytes = memInfo.CurrentUsage;",
                "if (vtable == IntPtr.Zero)",
                "if (methodPtr == IntPtr.Zero)",
                "return !matchTargetLuid && enumerationFinished && queriedAnyAdapter;",
                "Marshal.Release(adapter3Ptr);",
                "Marshal.Release(adapterPtr);",
                "Marshal.Release(factoryPtr);",
            ):
                self.assertIn(
                    required,
                    source,
                    f"{rel_path} 缺少预期 DXGI ABI 或健壮性实现片段: {required}",
                )

        demo1 = sources["DlcvDemo/CudaMemoryInfo.cs"]
        demo2 = sources["DlcvDemo2/CudaMemoryInfo.cs"]
        marker = "private static bool TryGetProcessUsedBytes("
        end_marker = "private static bool TryGetDeviceTotalBytes("
        demo1_core = demo1[demo1.index(marker) : demo1.index(end_marker)].replace(
            "不影响模型信息本身。", "不影响主流程。"
        )
        demo2_core = demo2[demo2.index(marker) : demo2.index(end_marker)].replace(
            "不影响模型加载和推理。", "不影响主流程。"
        )
        self.assertEqual(
            demo1_core,
            demo2_core,
            "DlcvDemo 与 DlcvDemo2 的 DXGI 显存核心查询实现应保持完全一致",
        )


if __name__ == "__main__":
    unittest.main()
