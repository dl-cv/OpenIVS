import unittest
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


class CSharpSharedIndexSourceTest(unittest.TestCase):
    def test_loader_uses_final_json_shared_exports(self):
        source = (ROOT / "DlcvCsharpApi" / "DllLoader.cs").read_text(encoding="utf-8-sig")
        for name in (
            "dlcv_register_dvs_model",
            "dlcv_get_dvs_model",
            "dlcv_get_index_type",
            "dlcv_bind_index",
            "dlcv_get_all_models",
        ):
            self.assertIn(name, source)
        for removed in (
            "dlcv_register_dvs_model_c",
            "dlcv_get_dvs_model_c",
            "dlcv_get_index_type_c",
            "dlcv_bind_index_c",
            "dlcv_unbind_index_c",
            "dlcv_get_model_info_c",
            "dlcv_register_flow_c",
            "dlcv_get_flow_info_c",
            "dlcv_free_flow_c",
            "openivs_flow_",
            "SharedFlowRegistry",
        ):
            self.assertNotIn(removed, source)
        selection_start = source.index("GetSingleLoadedLoaderForDvsRegistration")
        selection_end = source.index("internal static List<DllLoader> GetLoadedLoaders", selection_start)
        selection = source[selection_start:selection_end]
        self.assertIn("_instance._moduleHandle == IntPtr.Zero", selection)
        self.assertIn("CreateLoader(DogProvider.Sentinel)", selection)
        self.assertNotIn("无法登记不含子模型的 DVS", selection)
        self.assertIn("SharedIndexJsonDelegate", source)
        self.assertIn('new JObject { ["model_index"] = index }', source)
        self.assertIn("if (code == 2)", source)

    def test_cpp_loader_uses_json_shared_exports_and_safe_release(self):
        header = (ROOT / "dlcv_infer_cpp" / "dlcv_infer.h").read_text(encoding="utf-8-sig")
        source = (ROOT / "dlcv_infer_cpp" / "dlcv_infer.cpp").read_text(encoding="utf-8-sig")
        self.assertIn(
            "typedef const char* (DLCV_INFER_NATIVE_CALL *JsonRequestFuncType)(const char* config_str);",
            header,
        )
        self.assertIn(
            "typedef void (DLCV_INFER_NATIVE_CALL *JsonFreeFuncType)(const char* result_ptr);",
            header,
        )
        for removed_type in (
            "SharedIndexJsonFuncType",
            "FreeModelResultFuncType",
            "FreeResultFuncType",
            "LoadModelFuncType",
            "FreeModelFuncType",
            "GetModelInfoFuncType",
            "InferFuncType",
        ):
            self.assertNotIn(removed_type, header)
        for name in (
            'ResolveSymbol(hModule, "dlcv_register_dvs_model")',
            'ResolveSymbol(hModule, "dlcv_get_dvs_model")',
            'ResolveSymbol(hModule, "dlcv_get_index_type")',
            'ResolveSymbol(hModule, "dlcv_bind_index")',
        ):
            self.assertIn(name, source)
        for removed in (
            'ResolveSymbol(hModule, "dlcv_register_dvs_model_c")',
            'ResolveSymbol(hModule, "dlcv_get_dvs_model_c")',
            'ResolveSymbol(hModule, "dlcv_get_index_type_c")',
            'ResolveSymbol(hModule, "dlcv_bind_index_c")',
        ):
            self.assertNotIn(removed, source)
        invoke_start = source.index("json InvokeSharedJson(")
        invoke_end = source.index("int ReadSharedResponseCode", invoke_start)
        invoke = source[invoke_start:invoke_end]
        self.assertLess(invoke.index("if (freeResult == nullptr)"), invoke.index("function(request.c_str())"))
        self.assertIn("SharedResultDeleter", source)
        self.assertIn("std::unique_ptr<const char, SharedResultDeleter>", source)
        query_start = source.index("int DllLoader::QueryIndexType")
        query_end = source.index("int DllLoader::BindIndex", query_start)
        query = source[query_start:query_end]
        self.assertIn("if (code == 2) return 0;", query)
        self.assertIn('result.at("resource_type")', query)
        release_start = source.index("int DllLoader::ReleaseIndex")
        release_end = source.index("int DllLoader::RegisterDvsModel", release_start)
        release = source[release_start:release_end]
        self.assertIn("dlcv_free_model(request.c_str())", release)
        self.assertNotIn("dlcv_free_model_c", release)

    def test_csharp_project_has_no_native_flow_registry_dependency(self):
        project_path = ROOT / "DlcvCsharpApi" / "DlcvCsharpApi.csproj"
        project_text = project_path.read_text(encoding="utf-8-sig")
        self.assertFalse((ROOT / "DlcvCsharpApi" / "flow" / "SharedFlowRegistry.cs").exists())
        self.assertNotIn("SharedFlowRegistry.cs", project_text)
        self.assertNotIn("dlcv_infer_cpp.vcxproj", project_text)
        self.assertNotIn("CollectFlowRuntime", project_text)
        ET.parse(project_path)

    def test_model_registers_final_dvs_descriptor_and_uses_unified_free(self):
        source = (ROOT / "DlcvCsharpApi" / "Model.cs").read_text(encoding="utf-8-sig")
        start = source.index("private void InitializeDvsMode")
        end = source.index("private void InitializeDvtMode", start)
        registration = source[start:end]
        for field in (
            '["schema_version"]',
            '["dvs_type"]',
            '["model_path"]',
            '["device_id"]',
            '["pipeline"]',
            '["model_bindings"]',
        ):
            self.assertIn(field, registration)
        self.assertNotIn('["provider"]', registration)
        self.assertNotIn('["flow_type"]', registration)
        self.assertNotIn('["source_path"]', registration)
        self.assertIn("RegisterDvsModel", registration)
        self.assertIn("FreeModelIndex", source)
        self.assertNotIn("UnbindIndex", source)
        self.assertNotIn("AllocateFlowModelIndex", source)
        self.assertIn("CreateBorrowedDvsChild", source)

    def test_get_all_models_preserves_module_snapshots(self):
        source = (ROOT / "DlcvCsharpApi" / "Utils.cs").read_text(encoding="utf-8-sig")
        self.assertIn("public static JObject GetAllModels()", source)
        self.assertIn('["modules"] = modules', source)
        self.assertIn('snapshot["module_path"]', source)
        self.assertIn("底层模型快照缺少有效状态字段", source)
        self.assertIn("底层模型快照结构无效", source)
        self.assertIn("DllLoader.GetLoadedLoaders()", source)
        self.assertNotIn('snapshot["provider"] =', source)
        self.assertNotIn("DllLoader.Instance.GetAllModels", source)


    def test_model_info_keeps_managed_indexes_and_full_dvs_descriptor(self):
        source = (ROOT / "DlcvCsharpApi" / "Model.cs").read_text(encoding="utf-8-sig")
        dvt_start = source.index("private JObject GetModelInfoDvt")
        dvt_end = source.index("public Tuple<JObject, IntPtr> InferInternal", dvt_start)
        dvt = source[dvt_start:dvt_end]
        self.assertIn('resultObject["model_index"] = modelIndex', dvt)
        self.assertIn('resultObject["code"].Value<int>() == 0', dvt)

        dvs_start = source.index("public JObject GetDvsModelInfo()")
        dvs_end = source.index("private JObject GetModelInfoDvp", dvs_start)
        dvs = source[dvs_start:dvs_end]
        self.assertIn("_dllLoader.GetDvsModel(modelIndex)", dvs)
        for field in (
            '"loaded_model_meta"',
            '"model_info"',
            '"input_model_node_id"',
            '"output_model_node_id"',
        ):
            self.assertIn(field, dvs)

    def test_cpp_consumers_use_json_index_query(self):
        cases = (
            ("dlcv_infer_cpp/dlcv_infer_c_api.cpp", "nativeLoader.QueryIndexType(modelIndex)"),
            ("dlcv_infer_cpp/flow/FlowGraphModel.cpp", "preferredDllLoader->QueryIndexType(modelIndex)"),
        )
        for filename, expected in cases:
            source = (ROOT / filename).read_text(encoding="utf-8-sig")
            self.assertIn(expected, source)
            self.assertNotIn("getIndexType(modelIndex)", source)
            self.assertNotIn("queryType(modelIndex)", source)

    def test_mixed_bridge_exposes_dvs_info_and_final_index_factory(self):
        bridge = (ROOT / "DlcvCSharpCppTest" / "Bridge" / "NativeModel.cpp").read_text(
            encoding="utf-8-sig"
        )
        managed = (ROOT / "DlcvCSharpCppTest" / "Bridge" / "CppModel.cpp").read_text(
            encoding="utf-8-sig"
        )
        self.assertIn("CreateModelFromIndex", bridge)
        self.assertIn("GetDvsModelInfo", bridge)
        self.assertIn("GetDvsModelInfo", managed)


if __name__ == "__main__":
    unittest.main()
