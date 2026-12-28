using Aura.Core.Settings;
using System.Security.Cryptography;
using Aura.Core.Logging;

namespace Aura.Core.SystemIntegration;

/// <summary>
/// Проверка того, что скачанный установщик — действительно наш.
///
/// ЗАЧЕМ. Обновление запускает скачанный exe, а приложение работает с правами
/// администратора. До этого единственной проверкой было «файл больше мегабайта»:
/// всё, что прилетело по ссылке из релиза, запускалось как есть.
///
/// ТРИ СЛОЯ, от дешёвого к строгому:
///
/// 1. ЭТО ВООБЩЕ ИСПОЛНЯЕМЫЙ ФАЙЛ WINDOWS. Ловит самый частый случай — вместо
///    установщика приехала страница ошибки или обрезанный ответ CDN.
///
/// 2. SHA-256 СОВПАДАЕТ С ОПУБЛИКОВАННЫМ. Слепок лежит отдельным файлом релиза и
///    приезжает по ответу API (api.github.com), а сам установщик — с другого хоста
///    (objects.githubusercontent.com). Подмена на стороне раздачи не проходит.
///
/// 3. ПОДПИСЬ НАШИМ КЛЮЧОМ. Слепок подписан закрытым ключом ECDSA P-256, который
///    НИКОГДА не попадает ни в репозиторий, ни на GitHub. Только этот слой защищает
///    от угона аккаунта: слепок, выложенный злоумышленником, он подписать не сможет.
///
/// Пока <see cref="PublicKeyBase64"/> пуст, третий слой выключен, и об этом честно
/// пишется в лог при каждом обновлении. Как завести ключ — см. README.
/// </summary>
internal static class UpdateVerification
{
    /// <summary>
    /// Открытый ключ ECDSA P-256 в формате SubjectPublicKeyInfo (DER), base64.
    ///
    /// Пустая строка = ключ ещё не заведён. Значение вписывается СЮДА, в исходник:
    /// оно должно ехать вместе со сборкой, а не подтягиваться из сети или настроек —
    /// иначе смысл проверки теряется.
    /// </summary>
    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE4tsNozJrEr11M9TagqvvkZNFRHUovbwGz0QFMs0wz2Kr" +
        "qMvJKaCRIoBfwxHMtzv1/uV59O7z8u77G60F9BwqSA==";

    /// <summary>
    /// Хосты, с которых вообще позволено что-то скачивать. Ссылка приходит из ответа
    /// GitHub, но доверять ей вслепую нельзя: поле в JSON — это просто строка.
    /// </summary>
    public static bool IsTrustedHost(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>SHA-256 файла в нижнем регистре hex.</summary>
    public static string Sha256File(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Sha256Stream(stream);
    }

    /// <summary>
    /// SHA-256 содержимого потока с начала. Позиция потока после вызова —
    /// в конце; вызывающий перематывает сам, если поток ему ещё нужен.
    /// </summary>
    public static string Sha256Stream(Stream stream)
    {
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Начинается ли файл с сигнатуры PE («MZ»). Страница ошибки, HTML-заглушка
    /// прокси и обрезанная закачка сюда не проходят.
    /// </summary>
    public static bool LooksLikeWindowsExecutable(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            return LooksLikeWindowsExecutable(stream);
        }
        catch { return false; }
    }

    /// <summary>То же для уже открытого потока.</summary>
    public static bool LooksLikeWindowsExecutable(Stream stream)
    {
        stream.Position = 0;
        return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
    }

    /// <summary>
    /// Вытащить слепок из текста файла .sha256. Понимает и голый hex, и обычный
    /// формат sha256sum («&lt;hex&gt; *имя-файла»).
    /// </summary>
    public static string? ParseDigest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string first = text.Trim().Split('\n')[0].Trim();
        string hex = first.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        if (hex.Length != 64) return null;
        foreach (char c in hex)
            if (!Uri.IsHexDigit(c)) return null;
        return hex.ToLowerInvariant();
    }

    /// <summary>
    /// Проверить подпись слепка нашим ключом.
    ///
    /// Принимаем оба принятых формата подписи ECDSA: «сырой» r||s, который отдаёт
    /// .NET, и DER-последовательность, которую отдаёт openssl. Так подписывать можно
    /// чем удобно, не подгоняя инструмент под проверяющего.
    ///
    /// Ключ передаётся параметром, а не читается из константы: так проверку можно
    /// прогнать тестами на сгенерированной паре, не делая саму константу изменяемой.
    /// </summary>
    public static bool VerifySignature(string publicKeyBase64, string digestHex, byte[] signature, out string error)
    {
        error = "";
        if (publicKeyBase64.Length == 0) { error = Loc.Text("открытый ключ не заведён", "No public key configured"); return false; }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);

            byte[] hash = Convert.FromHexString(digestHex);
            if (ecdsa.VerifyHash(hash, signature)) return true;
            if (ecdsa.VerifyHash(hash, signature, DSASignatureFormat.Rfc3279DerSequence)) return true;

            error = Loc.Text("подпись не соответствует слепку", "Signature does not match the digest");
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Текст, подписанный второй подписью релиза: версия и слепок установщика вместе.
    ///
    /// ЗАЧЕМ. Первая подпись (.sig) заверяет только байты установщика. Угнав
    /// аккаунт GitHub, можно выложить релиз «9.9.9» со СТАРЫМ, честно подписанным
    /// установщиком, в котором есть уже исправленная дыра, и Aura послушно
    /// откатилась бы на него. Вторая подпись (.sig2) связывает слепок с номером
    /// версии: старый установщик под новым номером её не пройдёт, а подделать её
    /// без ключа нельзя.
    /// </summary>
    public static byte[] VersionMessage(string version, string digestHex) =>
        System.Text.Encoding.UTF8.GetBytes($"Aura release {version}\n{digestHex.ToLowerInvariant()}");

    /// <summary>Проверить вторую подпись: версия плюс слепок (см. <see cref="VersionMessage"/>).</summary>
    public static bool VerifyVersionSignature(string publicKeyBase64, string version, string digestHex,
                                              byte[] signature, out string error)
    {
        error = "";
        if (publicKeyBase64.Length == 0) { error = Loc.Text("открытый ключ не заведён", "No public key configured"); return false; }
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            byte[] message = VersionMessage(version, digestHex);
            if (ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256)) return true;
            if (ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return true;
            error = Loc.Text("подпись не соответствует версии и слепку", "Signature does not match the version and digest");
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Полная проверка скачанного установщика. Бросает, если файл нельзя запускать.
    ///
    /// <paramref name="publishedDigest"/> и <paramref name="signature"/> — содержимое
    /// файлов релиза .sha256 и .sig; null означает «в релизе такого файла нет».
    /// </summary>
    public static void EnsureTrusted(string filePath, string? publishedDigest, byte[]? signature) =>
        EnsureTrusted(filePath, publishedDigest, signature, PublicKeyBase64);

    /// <summary>То же с явным ключом — для тестов, см. <see cref="VerifySignature"/>.</summary>
    public static void EnsureTrusted(string filePath, string? publishedDigest, byte[]? signature, string publicKeyBase64)
    {
        using var stream = File.OpenRead(filePath);
        EnsureTrusted(stream, publishedDigest, signature, publicKeyBase64);
    }

    /// <summary>
    /// Открыть проверенный установщик так, чтобы его нельзя было подменить до запуска,
    /// и вернуть удерживающий хендл. Держать до <c>Process.Start</c> включительно.
    ///
    /// ЗАЧЕМ ИМЕННО ХЕНДЛ. Проверка по пути закрывает файл сразу после чтения, а
    /// запускается он позже и открывается заново. Между этими двумя моментами файл
    /// лежит в каталоге, доступном на запись любому процессу пользователя, — и его
    /// можно заменить на произвольный exe уже ПОСЛЕ того, как подпись сошлась.
    /// Приложение работает с правами администратора, поэтому подменённый установщик
    /// стартовал бы с высоким уровнем целостности без запроса UAC.
    ///
    /// <see cref="FileShare.Read"/> оставляет другим только чтение: запись, удаление
    /// и переименование файла запрещены, пока хендл жив. Повторная проверка перед
    /// запуском окно не закрывает — закрывает именно непрерывное владение.
    /// </summary>
    public static FileStream OpenVerified(string filePath, string? publishedDigest, byte[]? signature) =>
        OpenVerified(filePath, publishedDigest, signature, PublicKeyBase64);

    /// <summary>
    /// То же с обязательной второй подписью, привязанной к версии: так проверяет
    /// само обновление (см. <see cref="VersionMessage"/>).
    /// </summary>
    public static FileStream OpenVerified(string filePath, string? publishedDigest, byte[]? signature,
                                          string version, byte[]? versionSignature, string? publicKeyBase64 = null)
    {
        string key = publicKeyBase64 ?? PublicKeyBase64;
        var stream = OpenVerified(filePath, publishedDigest, signature, key);
        try
        {
            if (key.Length == 0) return stream;
            if (versionSignature is null || versionSignature.Length == 0)
                throw new InvalidOperationException(
                    Loc.Text("В релизе нет подписи, привязанной к версии, — обновление отменено.", "Update canceled because this release has no version signature."));
            string actual = Sha256Stream(stream);
            stream.Position = 0;
            if (!VerifyVersionSignature(key, version, actual, versionSignature, out string error))
                throw new InvalidOperationException(
                    (Loc.English ? $"Update canceled. Invalid signature for version {version} ({error})." : $"Подпись версии {version} недействительна ({error}) — обновление отменено."));
            Log.Info("Update", $"Подпись версии {version} верна");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>То же с явным ключом — для тестов.</summary>
    public static FileStream OpenVerified(string filePath, string? publishedDigest, byte[]? signature, string publicKeyBase64)
    {
        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            EnsureTrusted(stream, publishedDigest, signature, publicKeyBase64);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            // Забракованный файл вызывающий должен суметь удалить
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Проверка содержимого уже открытого потока. Отдельная перегрузка нужна, чтобы
    /// <see cref="OpenVerified"/> проверял ровно те байты, которые останутся под
    /// замком, а не перечитывал файл по пути.
    /// </summary>
    public static void EnsureTrusted(Stream stream, string? publishedDigest, byte[]? signature, string publicKeyBase64)
    {
        // Установщик весит ~156 МБ; крохотный файл = страница ошибки, а не сборка
        if (stream.Length < 1024 * 1024)
            throw new InvalidOperationException(
                (Loc.English ? $"The download is too small ({stream.Length} bytes). The release link may be broken." : $"Скачанный файл подозрительно мал ({stream.Length} байт) — ссылка на релиз битая."));

        if (!LooksLikeWindowsExecutable(stream))
            throw new InvalidOperationException(
                Loc.Text("Скачанный файл не является программой Windows — обновление отменено.", "Update canceled. The downloaded file is not a Windows executable."));

        string actual = Sha256Stream(stream);
        string? expected = ParseDigest(publishedDigest);

        if (expected is not null && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                Loc.Text("Контрольная сумма установщика не совпадает с опубликованной — обновление отменено.", "Update canceled. The installer checksum differs from the published checksum."));

        if (publicKeyBase64.Length == 0)
        {
            // Честно и громко: третьего слоя нет, и это видно в логе каждого обновления
            Log.Warn("Update", "Ключ подписи обновлений не заведён — установщик проверен только " +
                               $"по контрольной сумме ({(expected is null ? "и та не опубликована" : "совпала")})");
            if (expected is null)
                throw new InvalidOperationException(
                    Loc.Text("В релизе нет ни подписи, ни контрольной суммы — проверить установщик нечем.", "Cannot verify the installer because this release has no signature or checksum."));
            return;
        }

        if (signature is null || signature.Length == 0)
            throw new InvalidOperationException(
                Loc.Text("Релиз не подписан ключом проекта — обновление отменено.", "Update canceled because the release lacks a signature from the project key."));

        if (!VerifySignature(publicKeyBase64, actual, signature, out string error))
            throw new InvalidOperationException((Loc.English ? $"Update canceled. Invalid installer signature ({error})." : $"Подпись установщика недействительна ({error}) — обновление отменено."));

        Log.Info("Update", $"Установщик проверен: SHA-256 {actual[..16]}…, подпись ключом проекта верна");
    }
}
