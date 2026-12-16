"""检查 DlcvDemo 多语言词典覆盖、台灣正體中文用詞規範及參數支援。"""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[1]
I18N_PATH = ROOT / "DlcvDemo" / "I18n.cs"
UI_OPTIONS_PATH = ROOT / "DlcvDemo" / "UiTestOptions.cs"

FORBIDDEN_HK_TERMS = (
    "軟件", "熒幕", "相片", "揀選", "電郵", "私隱", "上載", "戶口",
    "數據庫", "數據集", "掣", "開啓", "網絡", "硬盤", "互聯網", "打印", "程式員",
)
FORBIDDEN_MAINLAND_TERMS = (
    "項目", "文件夾", "數據", "硬件", "內存", "顯卡", "顯存", "默認", "設置",
    "信息", "消息", "模塊", "插件", "組件", "服務器", "端口", "設備", "視頻",
    "屏幕", "鼠標", "光標", "進程", "線程", "隊列", "緩存", "加載", "保存",
    "導入", "導出", "刷新", "撤銷", "剪切", "粘貼", "拷貝", "卸載", "禁用",
    "選中", "查看", "搜索", "添加", "應用", "重置", "恢復", "鏈接", "推理",
    "大模型", "置信度", "掩膜", "批量", "分辨率", "裁剪", "加密狗",
    "實時", "當前", "暫無", "生成", "覆蓋", "界面", "獲取", "本程序", "測試程序",
    "非監督式", "顯示記憶體", "視訊記憶體",
)
FORBIDDEN_NON_MOE_GLYPHS = ("爲", "裏", "綫", "啓", "着", "占", "于")


def parse_dictionary_entries(source: str, field_name: str) -> dict:
    pattern = rf"private static readonly Dictionary<string, string> {field_name} = new Dictionary<string, string>\s*\{{(.*?)\n\s*\}};"
    match = re.search(pattern, source, re.DOTALL)
    if not match:
        raise AssertionError(f"未找到词典 {field_name}")
    body = match.group(1)
    entries = {}
    for k, v in re.findall(r'\{\s*"((?:[^"\\]|\\.)*)"\s*,\s*"((?:[^"\\]|\\.)*)"\s*\}', body):
        entries[k] = v
    return entries


class CsharpDemoI18nSourceTest(unittest.TestCase):
    def test_zh_hant_dictionary_covers_all_en_and_source_keys(self):
        source = I18N_PATH.read_text(encoding="utf-8-sig")
        en_dict = parse_dictionary_entries(source, "EnTranslations")
        zh_hant_dict = parse_dictionary_entries(source, "ZhHantTranslations")

        self.assertEqual(
            set(en_dict.keys()),
            set(zh_hant_dict.keys()),
            "EnTranslations 与 ZhHantTranslations 键集合必须一致",
        )

        calls = set()
        for cs_path in list((ROOT / "DlcvDemo").glob("*.cs")) + list((ROOT / "Test" / "desktop_projects").glob("*.cs")):
            calls.update(re.findall(r'I18n\.T\("((?:[^"\\]|\\.)*)"\)', cs_path.read_text(encoding="utf-8-sig")))

        missing_en = sorted(calls - set(en_dict.keys()))
        missing_hant = sorted(calls - set(zh_hant_dict.keys()))
        self.assertEqual([], missing_en, f"EnTranslations 缺少词条: {missing_en}")
        self.assertEqual([], missing_hant, f"ZhHantTranslations 缺少词条: {missing_hant}")

    def test_zh_hant_follows_taiwan_terminology_and_moe_glyphs(self):
        source = I18N_PATH.read_text(encoding="utf-8-sig")
        zh_hant_dict = parse_dictionary_entries(source, "ZhHantTranslations")

        for key, value in zh_hant_dict.items():
            self.assertTrue(value.strip(), f"繁中译文不能为空: {key}")
            for term in FORBIDDEN_HK_TERMS:
                self.assertNotIn(term, value, f"禁止港式用词 {term!r}: {key} -> {value}")
            for term in FORBIDDEN_MAINLAND_TERMS:
                self.assertNotIn(term, value, f"禁止大陆直译用词 {term!r}: {key} -> {value}")
            for glyph in FORBIDDEN_NON_MOE_GLYPHS:
                self.assertNotIn(glyph, value, f"禁止非标准字形 {glyph!r}: {key} -> {value}")
            # 仅“說明文件”作“文件”，计算机文件必须译为“檔案”
            self.assertNotIn("文件", value, f"计算机文件应译为“檔案”: {key} -> {value}")

            key_placeholders = re.findall(r"\{[0-9]+(?::[^}]+)?\}", key)
            val_placeholders = re.findall(r"\{[0-9]+(?::[^}]+)?\}", value)
            self.assertEqual(
                key_placeholders,
                val_placeholders,
                f"占位符不一致: {key} -> {value}",
            )
            self.assertEqual(
                key.startswith(r"\n"),
                value.startswith(r"\n"),
                f"前导换行不一致: {key} -> {value}",
            )

    def test_zh_hant_enabled_in_i18n_and_ui_options(self):
        i18n_source = I18N_PATH.read_text(encoding="utf-8-sig")
        self.assertIn('internal const string TraditionalChinese = "zh-Hant";', i18n_source)
        self.assertIn('new LanguageOption(Chinese, "简体中文")', i18n_source)
        self.assertIn('new LanguageOption(TraditionalChinese, "繁體中文")', i18n_source)
        self.assertIn('new LanguageOption(English, "English")', i18n_source)
        self.assertIn("{ TraditionalChinese, ZhHantTranslations }", i18n_source)
        self.assertIn("GetLanguageButtonText(", i18n_source)
        self.assertIn('"語言(Language)"', i18n_source)
        self.assertIn('"语言(Language)"', i18n_source)

        ui_options_source = UI_OPTIONS_PATH.read_text(encoding="utf-8-sig")
        self.assertIn("I18n.CanonicalizeLanguage(value)", ui_options_source)
        self.assertIn("I18n.IsSupportedLanguage(", ui_options_source)
        self.assertIn("zh-Hant", ui_options_source)


if __name__ == "__main__":
    unittest.main()
