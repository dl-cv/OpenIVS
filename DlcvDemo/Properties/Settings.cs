using System;

namespace DlcvDemo.Properties
{
    internal sealed partial class Settings
    {
        internal static bool UpgradeIfNeeded(
            Settings settings,
            Action upgradeAction = null,
            Action saveAction = null)
        {
            if (settings == null || settings.SettingsUpgraded)
            {
                return false;
            }

            string currentModelPath = settings.LastModelPath;
            string currentImagePath = settings.LastImagePath;
            try
            {
                if (upgradeAction != null)
                {
                    upgradeAction();
                }
                else
                {
                    settings.Upgrade();
                }
            }
            catch
            {
                // 旧版本配置文件损坏时忽略迁移异常，避免阻塞程序启动。
            }

            if (!string.IsNullOrEmpty(currentModelPath))
            {
                settings.LastModelPath = currentModelPath;
            }
            if (!string.IsNullOrEmpty(currentImagePath))
            {
                settings.LastImagePath = currentImagePath;
            }

            settings.SettingsUpgraded = true;
            try
            {
                if (saveAction != null)
                {
                    saveAction();
                }
                else
                {
                    settings.Save();
                }
            }
            catch
            {
            }
            return true;
        }
    }
}
