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
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, @"DlcvDemo\bin\DlcvDemo.exe")))
                dir = dir.Parent;
            if (dir == null)
                throw new FileNotFoundException("未找到 DlcvDemo.exe");

            var demo = Assembly.LoadFrom(Path.Combine(dir.FullName, @"DlcvDemo\bin\DlcvDemo.exe"));
            var type = demo.GetType("DlcvDemo.Properties.Settings", true);
            var migrate = type.GetMethod("UpgradeIfNeeded", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(type.FullName, "UpgradeIfNeeded");

            void Check(string name, MemoryProvider provider, string model, string image, int upgrades)
            {
                var settings = (ApplicationSettingsBase)Activator.CreateInstance(type, nonPublic: true);
                settings.Providers.Clear();
                settings.Providers.Add(provider);
                foreach (SettingsProperty property in settings.Properties)
                    property.Provider = provider;

                migrate.Invoke(settings, null);
                settings.Reload();
                if (!Equals(settings["LastModelPath"], model) || !Equals(settings["LastImagePath"], image)
                    || !Equals(settings["SettingsUpgraded"], true) || provider.Upgrades != upgrades || provider.Saves != 1)
                {
                    throw new InvalidOperationException($"{name} 失败，模型={settings["LastModelPath"]}，图片={settings["LastImagePath"]}，"
                        + $"标记={settings["SettingsUpgraded"]}，升级={provider.Upgrades}，保存={provider.Saves}");
                }
                Console.WriteLine("PASS " + name);
            }

            var first = new MemoryProvider();
            Check("首次升级继承两条路径", first, "old.dvt", "old.png", 1);
            first.Model = "";
            first.Image = "new.png";
            Check("同版本重启保留主动清空的路径且不重复保存", first, "", "new.png", 1);
            Check("保留当前模型并补齐图片", new MemoryProvider { Model = "new.dvt" }, "new.dvt", "old.png", 0);
            Check("保留当前图片并补齐模型", new MemoryProvider { Image = "new.png" }, "old.dvt", "new.png", 0);
            Check("保留当前两条路径", new MemoryProvider { Model = "new.dvt", Image = "new.png" }, "new.dvt", "new.png", 0);
            Check("跳过损坏的旧配置", new MemoryProvider { Corrupt = true }, "", "", 1);
            Check("无旧配置时保留默认值", new MemoryProvider { HasPrevious = false }, "", "", 1);
            Check("无旧配置时保留已有模型", new MemoryProvider { HasPrevious = false, Model = "new.dvt" }, "new.dvt", "", 0);
            return 0;
        }

        private sealed class MemoryProvider : SettingsProvider, IApplicationSettingsProvider
        {
            internal MemoryProvider() => Initialize("Memory", null);

            public override string ApplicationName { get; set; }
            internal string Model = "", Image = "";
            internal bool HasPrevious = true, Corrupt;
            internal int Upgrades, Saves;
            private bool? upgraded;

            public override SettingsPropertyValueCollection GetPropertyValues(SettingsContext context, SettingsPropertyCollection properties)
            {
                return new SettingsPropertyValueCollection
                {
                    new SettingsPropertyValue(properties["LastModelPath"]) { PropertyValue = Model },
                    new SettingsPropertyValue(properties["LastImagePath"]) { PropertyValue = Image },
                    new SettingsPropertyValue(properties["SettingsUpgraded"]) { SerializedValue = upgraded?.ToString() ?? properties["SettingsUpgraded"].DefaultValue }
                };
            }

            public override void SetPropertyValues(SettingsContext context, SettingsPropertyValueCollection values)
            {
                Saves++;
                Model = (string)values["LastModelPath"].PropertyValue;
                Image = (string)values["LastImagePath"].PropertyValue;
                upgraded = (bool)values["SettingsUpgraded"].PropertyValue;
            }

            public void Upgrade(SettingsContext context, SettingsPropertyCollection properties)
            {
                Upgrades++;
                if (Corrupt)
                    throw new ConfigurationErrorsException();
                if (HasPrevious)
                {
                    Model = "old.dvt";
                    Image = "old.png";
                }
            }

            public SettingsPropertyValue GetPreviousVersion(SettingsContext context, SettingsProperty property)
            {
                if (Corrupt)
                    throw new ConfigurationErrorsException();
                string previous = property.Name == "LastModelPath" ? "old.dvt" : "old.png";
                return new SettingsPropertyValue(property) { PropertyValue = HasPrevious ? previous : null };
            }

            public void Reset(SettingsContext context) => throw new NotSupportedException();
        }
    }
}
