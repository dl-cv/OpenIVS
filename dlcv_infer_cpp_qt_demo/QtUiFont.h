#pragma once

#include <QApplication>
#include <QCoreApplication>
#include <QDir>
#include <QFileInfo>
#include <QFont>
#include <QFontDatabase>
#include <QProcessEnvironment>
#include <QString>
#include <QStringList>

namespace dlcv_qt_font {

inline void appendUniqueDir(QStringList& dirs, const QString& rawDir) {
    const QString trimmed = rawDir.trimmed();
    if (trimmed.isEmpty()) {
        return;
    }
    const QString cleaned = QDir::cleanPath(trimmed);
    for (const QString& existing : dirs) {
#ifdef _WIN32
        if (QString::compare(existing, cleaned, Qt::CaseInsensitive) == 0) {
            return;
        }
#else
        if (existing == cleaned) {
            return;
        }
#endif
    }
    dirs.append(cleaned);
}

inline QStringList harmonyOsFontSearchDirs(const QStringList& extraSearchDirs = {}) {
    QStringList dirs;
    const QProcessEnvironment env = QProcessEnvironment::systemEnvironment();
    appendUniqueDir(dirs, env.value(QStringLiteral("DLCV_FONT_DIR")));
    for (const QString& extraDir : extraSearchDirs) {
        appendUniqueDir(dirs, extraDir);
    }
    const QString appDir = QCoreApplication::applicationDirPath();
    if (!appDir.isEmpty()) {
        appendUniqueDir(dirs, appDir);
        appendUniqueDir(dirs, appDir + QStringLiteral("/bin"));
    }
#ifdef _WIN32
    appendUniqueDir(dirs, QStringLiteral("C:/dlcv/bin"));
#else
    appendUniqueDir(dirs, QDir::homePath() + QStringLiteral("/dlcv/bin"));
    appendUniqueDir(dirs, QStringLiteral("/root/dlcv/bin"));
    appendUniqueDir(dirs, QStringLiteral("/usr/share/fonts/truetype/harmonyos-sans-sc"));
#endif
    return dirs;
}

inline QString registerFontFile(const QString& filePath) {
    const QFileInfo info(filePath);
    if (!info.exists() || !info.isFile()) {
        return QString();
    }
    const int fontId = QFontDatabase::addApplicationFont(info.absoluteFilePath());
    if (fontId < 0) {
        return QString();
    }
    const QStringList families = QFontDatabase::applicationFontFamilies(fontId);
    if (families.isEmpty()) {
        return QString();
    }
    return families.front();
}

inline QString registerHarmonyOsFonts(const QStringList& extraSearchDirs = {}) {
    const QString regularName = QStringLiteral("HarmonyOS_Sans_SC_Regular.ttf");
    const QString boldName = QStringLiteral("HarmonyOS_Sans_SC_Bold.ttf");
    const QStringList searchDirs = harmonyOsFontSearchDirs(extraSearchDirs);
    QString primaryFamily;
    for (const QString& dirPath : searchDirs) {
        const QString regularFamily = registerFontFile(dirPath + QStringLiteral("/") + regularName);
        registerFontFile(dirPath + QStringLiteral("/") + boldName);
        if (!regularFamily.isEmpty()) {
            primaryFamily = regularFamily;
            break;
        }
    }
    return primaryFamily;
}

inline QString installApplicationUiFont(
    QApplication& app,
    int pointSize = 9,
    const QString& fallbackFamily = QStringLiteral("Microsoft YaHei"),
    const QStringList& extraSearchDirs = {}) {
    QString family = registerHarmonyOsFonts(extraSearchDirs);
    if (family.isEmpty()) {
        family = fallbackFamily;
    }
    if (!family.isEmpty()) {
        app.setFont(QFont(family, pointSize));
    }
    return family;
}

inline QString installUiTestFont(
    QApplication& app,
    int pointSize = 9,
    QString* errorMessage = nullptr,
    const QStringList& extraSearchDirs = {}) {
    QString family = registerHarmonyOsFonts(extraSearchDirs);
    if (family.isEmpty()) {
        const QStringList systemFallbacks = {
            QStringLiteral("C:/Windows/Fonts/msyh.ttc"),
            QStringLiteral("/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc"),
            QStringLiteral("/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc"),
        };
        for (const QString& candidate : systemFallbacks) {
            family = registerFontFile(candidate);
            if (!family.isEmpty()) {
                break;
            }
        }
    }
    if (family.isEmpty()) {
        if (errorMessage != nullptr) {
            *errorMessage = QStringLiteral("unable to load HarmonyOS Sans SC or system Chinese font");
        }
        return QString();
    }
    app.setFont(QFont(family, pointSize));
    return family;
}

}  // namespace dlcv_qt_font
