#pragma once

#include <QByteArray>
#include <QString>
#include <QtGlobal>
#if QT_VERSION >= QT_VERSION_CHECK(6, 0, 0)
#include <QStringDecoder>
#endif

#include <string>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace dlcv_qt_encoding {

inline QString decodeCodePage(const char* text, int length, unsigned int codePage) {
    if (text == nullptr || length == 0) {
        return QString();
    }
#ifdef _WIN32
    const int required = MultiByteToWideChar(codePage, 0, text, length, nullptr, 0);
    if (required > 0) {
        std::wstring wide(static_cast<size_t>(required), L'\0');
        const int converted = MultiByteToWideChar(codePage, 0, text, length, &wide[0], required);
        if (converted > 0) {
            return QString::fromStdWString(wide.substr(0, static_cast<size_t>(converted)));
        }
    }
#else
    (void)codePage;
#endif
    return QString::fromLocal8Bit(text, length);
}

inline QByteArray encodeCodePage(const QString& text, unsigned int codePage) {
    if (text.isEmpty()) {
        return QByteArray();
    }
#ifdef _WIN32
    const std::wstring wide = text.toStdWString();
    const int required = WideCharToMultiByte(
        codePage,
        0,
        wide.data(),
        static_cast<int>(wide.size()),
        nullptr,
        0,
        nullptr,
        nullptr);
    if (required > 0) {
        QByteArray bytes(required, '\0');
        const int converted = WideCharToMultiByte(
            codePage,
            0,
            wide.data(),
            static_cast<int>(wide.size()),
            bytes.data(),
            required,
            nullptr,
            nullptr);
        if (converted > 0) {
            bytes.resize(converted);
            return bytes;
        }
    }
#else
    (void)codePage;
#endif
    return text.toLocal8Bit();
}

inline QString decodeCategoryName(const char* name) {
    if (name == nullptr) {
        return QString();
    }
#ifdef _WIN32
    return decodeCodePage(name, static_cast<int>(std::char_traits<char>::length(name)), 936u);
#else
    return QString::fromUtf8(name);
#endif
}

inline QString decodeCategoryName(const std::string& name) {
    if (name.empty()) {
        return QString();
    }
#ifdef _WIN32
    return decodeCodePage(name.data(), static_cast<int>(name.size()), 936u);
#elif QT_VERSION >= QT_VERSION_CHECK(6, 0, 0)
    return QString::fromUtf8(name.data(), static_cast<qsizetype>(name.size()));
#else
    return QString::fromUtf8(name.data(), static_cast<int>(name.size()));
#endif
}

inline std::string encodeCategoryName(const QString& name) {
#ifdef _WIN32
    const QByteArray bytes = encodeCodePage(name, 936u);
#else
    const QByteArray bytes = name.toUtf8();
#endif
    return std::string(bytes.constData(), static_cast<size_t>(bytes.size()));
}

inline QString decodeUtf8OrLocal8Bit(const char* text) {
    if (text == nullptr) {
        return QStringLiteral("unknown error");
    }
    const QByteArray bytes(text);
    if (bytes.isEmpty()) {
        return QString();
    }
#ifdef _WIN32
    const int required = MultiByteToWideChar(
        CP_UTF8,
        MB_ERR_INVALID_CHARS,
        bytes.constData(),
        static_cast<int>(bytes.size()),
        nullptr,
        0);
    if (required > 0) {
        std::wstring wide(static_cast<size_t>(required), L'\0');
        const int converted = MultiByteToWideChar(
            CP_UTF8,
            MB_ERR_INVALID_CHARS,
            bytes.constData(),
            static_cast<int>(bytes.size()),
            &wide[0],
            required);
        if (converted > 0) {
            return QString::fromStdWString(wide.substr(0, static_cast<size_t>(converted)));
        }
    }
    return QString::fromLocal8Bit(bytes);
#else
#if QT_VERSION >= QT_VERSION_CHECK(6, 0, 0)
    QStringDecoder decoder(QStringDecoder::Utf8);
    const QString decoded = decoder.decode(bytes);
    if (!decoder.hasError() && decoded.toUtf8() == bytes) {
        return decoded;
    }
#else
    const QString decoded = QString::fromUtf8(bytes);
    if (decoded.toUtf8() == bytes) {
        return decoded;
    }
#endif
    return QString::fromLocal8Bit(bytes);
#endif
}

inline QString decodeUtf8OrLocal8Bit(const std::string& text) {
    return decodeUtf8OrLocal8Bit(text.c_str());
}

}  // namespace dlcv_qt_encoding
