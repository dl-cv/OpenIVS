using System;
using System.Configuration;
using System.IO;
using System.Reflection;

namespace DlcvCSharpTest
{
    internal static class DemoUserSettingsSelfTest
    {
        internal static int Run()
        {
            string demoExe = ResolveDemoExecutable();
            Assembly assembly = Assembly.LoadFrom(demoExe);
            Type settingsType = assembly.GetType("DlcvDemo.Properties.Settings", true);
            MethodInfo upgradeIfNeeded = settingsType.GetMethod(
                "UpgradeIfNeeded",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            if (upgradeIfNeeded == null)
            {
                throw new InvalidOperationException("未找到 DlcvDemo.Properties.Settings.UpgradeIfNeeded");
            }

            int failures = 0;
            Action<string, Action> check = (name, test) =>
            {
                try
                {
                    test();
                    Console.WriteLine("PASS " + name);
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.WriteLine("FAIL " + name + ": " + ex.Message);
                }
            };

            check("首次升级继承旧版模型与图片路径并标记已迁移", () =>
            {
                var settings = CreateIsolatedSettings(settingsType);
                int upgradeCalls = 0;
                int saveCalls = 0;
                Action upgradeAction = () =>
                {
                    upgradeCalls++;
                    settings["LastModelPath"] = @"C:\models\prev.dvt";
                    settings["LastImagePath"] = @"C:\images\prev.jpg";
                };
                Action saveAction = () => saveCalls++;

                bool migrated = (bool)upgradeIfNeeded.Invoke(null, new object[] { settings, upgradeAction, saveAction });
                AssertTrue(migrated, "首次迁移应返回 true");
                AssertEqual(1, upgradeCalls, "upgradeCalls");
                AssertEqual(1, saveCalls, "saveCalls");
                AssertEqual(@"C:\models\prev.dvt", (string)settings["LastModelPath"], "LastModelPath");
                AssertEqual(@"C:\images\prev.jpg", (string)settings["LastImagePath"], "LastImagePath");
                AssertEqual(true, (bool)settings["SettingsUpgraded"], "SettingsUpgraded");
            });

            check("已迁移版本再次启动不重复调用 Upgrade 且保留当前值", () =>
            {
                var settings = CreateIsolatedSettings(settingsType);
                settings["SettingsUpgraded"] = true;
                settings["LastModelPath"] = "";
                settings["LastImagePath"] = @"C:\images\current.jpg";
                int upgradeCalls = 0;
                int saveCalls = 0;
                Action upgradeAction = () =>
                {
                    upgradeCalls++;
                    settings["LastModelPath"] = @"C:\models\stale.dvt";
                    settings["LastImagePath"] = @"C:\images\stale.jpg";
                };
                Action saveAction = () => saveCalls++;

                bool migrated = (bool)upgradeIfNeeded.Invoke(null, new object[] { settings, upgradeAction, saveAction });
                AssertTrue(!migrated, "已迁移版本应返回 false");
                AssertEqual(0, upgradeCalls, "upgradeCalls");
                AssertEqual(0, saveCalls, "saveCalls");
                AssertEqual("", (string)settings["LastModelPath"], "LastModelPath");
                AssertEqual(@"C:\images\current.jpg", (string)settings["LastImagePath"], "LastImagePath");
            });

            check("当前版本已有非空路径时不覆盖为旧版本路径", () =>
            {
                var settings = CreateIsolatedSettings(settingsType);
                settings["LastModelPath"] = @"C:\models\new.dvt";
                settings["LastImagePath"] = "";
                Action upgradeAction = () =>
                {
                    settings["LastModelPath"] = @"C:\models\old.dvt";
                    settings["LastImagePath"] = @"C:\images\old.jpg";
                };
                int saveCalls = 0;
                Action saveAction = () => saveCalls++;

                bool migrated = (bool)upgradeIfNeeded.Invoke(null, new object[] { settings, upgradeAction, saveAction });
                AssertTrue(migrated, "首次迁移应返回 true");
                AssertEqual(1, saveCalls, "saveCalls");
                AssertEqual(@"C:\models\new.dvt", (string)settings["LastModelPath"], "LastModelPath");
                AssertEqual(@"C:\images\old.jpg", (string)settings["LastImagePath"], "LastImagePath");
                AssertEqual(true, (bool)settings["SettingsUpgraded"], "SettingsUpgraded");
            });

            check("旧配置损坏抛出异常时仍正常完成标记且不向外抛出", () =>
            {
                var settings = CreateIsolatedSettings(settingsType);
                int saveCalls = 0;
                Action upgradeAction = () => throw new ConfigurationErrorsException("simulated corrupt user.config");
                Action saveAction = () => saveCalls++;

                bool migrated = (bool)upgradeIfNeeded.Invoke(null, new object[] { settings, upgradeAction, saveAction });
                AssertTrue(migrated, "异常情况下也应完成本次迁移尝试");
                AssertEqual(1, saveCalls, "saveCalls");
                AssertEqual(true, (bool)settings["SettingsUpgraded"], "SettingsUpgraded");
            });

            return failures == 0 ? 0 : 1;
        }

        private static string ResolveDemoExecutable()
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "DlcvDemo", "bin", "DlcvDemo.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            throw new FileNotFoundException("未找到 DlcvDemo\\bin\\DlcvDemo.exe");
        }

        private static ApplicationSettingsBase CreateIsolatedSettings(Type settingsType)
        {
            var settings = (ApplicationSettingsBase)Activator.CreateInstance(settingsType, nonPublic: true);
            var provider = new MemorySettingsProvider();
            provider.Initialize("DemoUserSettingsSelfTest", null);
            settings.Providers.Clear();
            settings.Providers.Add(provider);
            foreach (SettingsProperty property in settings.Properties)
            {
                property.Provider = provider;
            }
            settings.Reload();
            return settings;
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static void AssertEqual<T>(T expected, T actual, string name)
        {
            if (!object.Equals(expected, actual))
            {
                throw new InvalidOperationException($"{name} 期望={expected}，实际={actual}");
            }
        }

        private sealed class MemorySettingsProvider : SettingsProvider
        {
            public override string ApplicationName { get; set; } = "DemoUserSettingsSelfTest";

            public override SettingsPropertyValueCollection GetPropertyValues(
                SettingsContext context,
                SettingsPropertyCollection properties)
            {
                var values = new SettingsPropertyValueCollection();
                foreach (SettingsProperty property in properties)
                {
                    values.Add(new SettingsPropertyValue(property)
                    {
                        SerializedValue = property.DefaultValue,
                        IsDirty = false
                    });
                }
                return values;
            }

            public override void SetPropertyValues(
                SettingsContext context,
                SettingsPropertyValueCollection values)
            {
            }
        }
    }
}
