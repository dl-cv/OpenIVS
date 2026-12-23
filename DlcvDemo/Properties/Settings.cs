using System;
using System.Configuration;
using System.Diagnostics;
using System.IO;

namespace DlcvDemo.Properties
{
    internal sealed partial class Settings
    {
        internal void UpgradeIfNeeded()
        {
            try
            {
                if (SettingsUpgraded)
                    return;

                bool needModel = string.IsNullOrEmpty(LastModelPath);
                bool needImage = string.IsNullOrEmpty(LastImagePath);
                try
                {
                    // Upgrade 会直接覆盖磁盘上的当前配置，已有路径时只读取缺失项。
                    if (needModel && needImage)
                        Upgrade();
                    else if (needModel)
                        LastModelPath = GetPreviousVersion(nameof(LastModelPath)) as string ?? "";
                    else if (needImage)
                        LastImagePath = GetPreviousVersion(nameof(LastImagePath)) as string ?? "";
                }
                catch (ConfigurationErrorsException)
                {
                    // 跳过损坏的旧配置，避免每次启动都重试。
                }

                SettingsUpgraded = true;
                Save();
            }
            catch (Exception ex) when (ex is ConfigurationErrorsException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Trace.TraceWarning("无法迁移用户配置: {0}", ex.GetType().Name);
            }
        }
    }
}
