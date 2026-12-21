using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Win32;

namespace EdgeExtensionInstaller;

internal static class Program
{
    private const string DeploymentFolderName = "EdgeExtensionInstaller";

    private const string PolicyRegistryPath =
        @"Software\Policies\Microsoft\Edge\ExtensionInstallForcelist";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    private static int Main()
    {
        try
        {
            Run();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine("ОШИБКА:");
            Console.WriteLine(ex.Message);
            Console.WriteLine();
            Console.WriteLine(ex);
            return 1;
        }
        finally
        {
            Console.WriteLine();
            Console.WriteLine("Нажмите любую клавишу для выхода...");

            try
            {
                Console.ReadKey();
            }
            catch
            {
                // Игнорируем отсутствие интерактивной консоли.
            }
        }
    }

    private static void Run()
    {
        Console.WriteLine("========================================");
        Console.WriteLine(" Edge Extension Installer");
        Console.WriteLine("========================================");
        Console.WriteLine();

        string localAppData =
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);

        string deploymentRoot = Path.Combine(
            localAppData,
            DeploymentFolderName);

        Directory.CreateDirectory(deploymentRoot);

        Console.WriteLine($"Каталог развертывания: {deploymentRoot}");

        string configPath = Path.Combine(
            AppContext.BaseDirectory,
            "config.json");

        Console.WriteLine($"Конфигурация: {configPath}");

        if (!File.Exists(configPath))
        {
            CreateDefaultConfig(configPath);

            Console.WriteLine();
            Console.WriteLine("Файл config.json не найден.");
            Console.WriteLine("Создан шаблон конфигурации:");
            Console.WriteLine(configPath);
            Console.WriteLine("Заполните его и запустите программу повторно.");

            return;
        }

        AppConfig config = LoadConfig(configPath);

        if (config.Extensions == null || config.Extensions.Count == 0)
        {
            throw new InvalidOperationException(
                "В config.json не указано ни одного расширения.");
        }

        string edgePath = FindEdgeExecutable(config.EdgeExecutablePath);

        Console.WriteLine($"Microsoft Edge: {edgePath}");

        if (!IsDomainJoined())
        {
            throw new InvalidOperationException(
                "Компьютер не обнаружен в домене Active Directory. " +
                "Для принудительной установки самостоятельно размещённого " +
                "расширения Edge требуется доменное присоединение.");
        }

        if (IsEdgeRunning())
        {
            throw new InvalidOperationException(
                "Microsoft Edge запущен. Полностью закройте Edge, " +
                "включая фоновые процессы, и повторите запуск.");
        }

        foreach (ExtensionConfig extension in config.Extensions)
        {
            BuildAndInstallExtension(
                extension,
                deploymentRoot,
                edgePath);
        }

        Console.WriteLine();
        Console.WriteLine("========================================");
        Console.WriteLine("Развертывание завершено.");
        Console.WriteLine("========================================");

        Console.WriteLine();
        Console.WriteLine("Важно: CRX, updates.xml и закрытый ключ");
        Console.WriteLine("сохранены в каталоге развертывания.");
        Console.WriteLine("Не удаляйте эти файлы.");

        if (config.OpenExtensionsPage)
        {
            Console.WriteLine();
            Console.WriteLine("Открываю edge://extensions/");

            Process.Start(new ProcessStartInfo
            {
                FileName = edgePath,
                Arguments = "edge://extensions/",
                UseShellExecute = true
            });
        }
    }

    private static AppConfig LoadConfig(string configPath)
    {
        try
        {
            string json = File.ReadAllText(
                configPath,
                Encoding.UTF8);

            AppConfig? config =
                JsonSerializer.Deserialize<AppConfig>(
                    json,
                    JsonOptions);

            if (config == null)
            {
                throw new InvalidDataException(
                    "Не удалось прочитать config.json.");
            }

            return config;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "Ошибка JSON в config.json.\n" +
                $"Причина: {ex.Message}\n" +
                $"Путь: {ex.Path}\n" +
                $"Строка: {ex.LineNumber}\n" +
                $"Позиция: {ex.BytePositionInLine}\n\n" +
                "Для Windows-путей в JSON используйте прямые слеши (/). " +
                "Например: D:/Extensions/qweasd/3.2.8_0\n" +
                "Либо экранируйте обратные слеши двойным символом (\\\\).",
                ex);
        }
    }

    private static void CreateDefaultConfig(string configPath)
    {
        var config = new AppConfig
        {
            EdgeExecutablePath = "",
            OpenExtensionsPage = true,
            Extensions =
            [
                new ExtensionConfig
                {
                    Path = "D:/Extensions/qweasd/3.2.8_0",
                    PrivateKeyPath = ""
                }
            ]
        };

        string json = JsonSerializer.Serialize(
            config,
            JsonOptions);

        File.WriteAllText(
            configPath,
            json,
            new UTF8Encoding(false));
    }

    private static void BuildAndInstallExtension(
        ExtensionConfig extension,
        string deploymentRoot,
        string edgePath)
    {
        Console.WriteLine();
        Console.WriteLine("----------------------------------------");
        Console.WriteLine("Обработка расширения");
        Console.WriteLine("----------------------------------------");

        if (string.IsNullOrWhiteSpace(extension.Path))
        {
            throw new InvalidDataException(
                "В конфигурации не указан Path расширения.");
        }

        string sourcePath = Path.GetFullPath(
            Environment.ExpandEnvironmentVariables(extension.Path));

        if (!Directory.Exists(sourcePath))
        {
            throw new DirectoryNotFoundException(
                $"Каталог расширения не найден: {sourcePath}");
        }

        string sourceManifestPath = Path.Combine(
            sourcePath,
            "manifest.json");

        if (!File.Exists(sourceManifestPath))
        {
            throw new FileNotFoundException(
                "В каталоге расширения отсутствует manifest.json.",
                sourceManifestPath);
        }

        DirectoryInfo sourceDirectory = new(sourcePath);
        DirectoryInfo? parentDirectory = sourceDirectory.Parent;

        if (parentDirectory == null)
        {
            throw new InvalidOperationException(
                "Не удалось определить имя расширения.");
        }

        // Имя расширения берётся из родительского каталога.
        // Например:
        // D:/Extensions/qweasd/3.2.8_0
        // Имя расширения: qweasd

        string extensionName = parentDirectory.Name;

        Console.WriteLine($"Имя: {extensionName}");
        Console.WriteLine($"Исходный каталог: {sourcePath}");

        JsonObject manifest = ReadManifest(sourceManifestPath);

        string version = GetManifestString(manifest, "version");

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidDataException(
                "В manifest.json отсутствует version.");
        }

        string manifestVersion =
            GetManifestString(manifest, "manifest_version");

        if (manifestVersion != "2" && manifestVersion != "3")
        {
            throw new InvalidDataException(
                $"Неподдерживаемый manifest_version: {manifestVersion}");
        }

        Console.WriteLine($"Версия: {version}");
        Console.WriteLine($"Manifest version: {manifestVersion}");

        string extensionRoot = Path.Combine(
            deploymentRoot,
            extensionName);

        string copiedSourcePath = Path.Combine(
            extensionRoot,
            "source");

        Directory.CreateDirectory(extensionRoot);

        if (Directory.Exists(copiedSourcePath))
        {
            Directory.Delete(copiedSourcePath, true);
        }

        CopyDirectory(
            sourcePath,
            copiedSourcePath);

        Console.WriteLine($"Рабочая копия: {copiedSourcePath}");

        string keyPath;

        if (!string.IsNullOrWhiteSpace(extension.PrivateKeyPath))
        {
            keyPath = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(
                    extension.PrivateKeyPath));

            if (!File.Exists(keyPath))
            {
                throw new FileNotFoundException(
                    $"Закрытый ключ из PrivateKeyPath не найден: {keyPath}",
                    keyPath);
            }

            Console.WriteLine($"Используется исходный PEM: {keyPath}");
        }
        else
        {
            keyPath = Path.Combine(
                extensionRoot,
                "private-key.pem");

            if (!File.Exists(keyPath))
            {
                Console.WriteLine(
                    "PrivateKeyPath не указан. Создаю новую пару RSA-ключей.");

                EnsurePrivateKey(keyPath);
            }
            else
            {
                Console.WriteLine(
                    $"Используется ранее созданный ключ: {keyPath}");
            }
        }

        // Загружаем закрытый ключ один раз.
        using RSA privateRsa = LoadPrivateKey(keyPath);

        // Получаем DER SubjectPublicKeyInfo.
        byte[] publicKey = privateRsa.ExportSubjectPublicKeyInfo();

        // Проверяем соответствие ключа из PEM ключу manifest.json.
        // При отсутствии manifest.key добавляем его.
        string extensionId = ValidateManifestKey(
            manifest,
            privateRsa,
            publicKey);

        Console.WriteLine($"ID расширения: {extensionId}");

        string updatesXmlPath = Path.Combine(
            extensionRoot,
            "updates.xml");

        string crxPath = copiedSourcePath + ".crx";

        string updatesXmlUri =
            new Uri(updatesXmlPath).AbsoluteUri;

        string crxUri =
            new Uri(crxPath).AbsoluteUri;

        // URL манифеста обновлений.
        manifest["update_url"] = updatesXmlUri;

        // Сохраняем публичный ключ в manifest, если его там не было.
        if (manifest["key"] == null)
        {
            manifest["key"] =
                Convert.ToBase64String(publicKey);
        }

        string copiedManifestPath = Path.Combine(
            copiedSourcePath,
            "manifest.json");

        File.WriteAllText(
            copiedManifestPath,
            manifest.ToJsonString(JsonOptions),
            new UTF8Encoding(false));

        if (File.Exists(crxPath))
        {
            File.Delete(crxPath);
        }

        PackExtension(
            edgePath,
            copiedSourcePath,
            keyPath);

        if (!File.Exists(crxPath))
        {
            throw new FileNotFoundException(
                "Microsoft Edge не создал CRX-файл.",
                crxPath);
        }

        ValidateCrxFile(crxPath);

        Console.WriteLine($"CRX создан: {crxPath}");

        WriteUpdateManifest(
            updatesXmlPath,
            extensionId,
            version,
            crxUri);

        Console.WriteLine($"Update manifest: {updatesXmlPath}");

        RegisterForceInstallPolicy(
            extensionId,
            updatesXmlUri);

        Console.WriteLine(
            "Политика ExtensionInstallForcelist зарегистрирована.");
    }

    private static JsonObject ReadManifest(string manifestPath)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(
                File.ReadAllText(manifestPath, Encoding.UTF8));

            return node as JsonObject
                ?? throw new InvalidDataException(
                    "Корневой объект manifest.json должен быть JSON-объектом.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Ошибка чтения manifest.json: {ex.Message}",
                ex);
        }
    }

    private static string GetManifestString(
        JsonObject manifest,
        string propertyName)
    {
        JsonNode? node = manifest[propertyName];

        return node?.ToString() ?? "";
    }

    private static void EnsurePrivateKey(string keyPath)
    {
        string? directory = Path.GetDirectoryName(keyPath);

        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException(
                "Не удалось определить каталог для закрытого ключа.");
        }

        Directory.CreateDirectory(directory);

        using RSA rsa = RSA.Create(2048);

        string pem = rsa.ExportPkcs8PrivateKeyPem();

        File.WriteAllText(
            keyPath,
            pem,
            new UTF8Encoding(false));
    }

    private static RSA LoadPrivateKey(string keyPath)
    {
        string pem = File.ReadAllText(
            keyPath,
            Encoding.UTF8);

        RSA rsa = RSA.Create();

        try
        {
            // Поддерживаются:
            // -----BEGIN PRIVATE KEY-----
            // PKCS#8
            //
            // -----BEGIN RSA PRIVATE KEY-----
            // PKCS#1

            rsa.ImportFromPem(pem);

            RSAParameters parameters =
                rsa.ExportParameters(false);

            if (parameters.Modulus == null ||
                parameters.Exponent == null)
            {
                throw new CryptographicException(
                    "В PEM отсутствуют параметры RSA-ключа.");
            }

            return rsa;
        }
        catch (Exception ex)
        {
            rsa.Dispose();

            throw new InvalidDataException(
                "Не удалось импортировать закрытый RSA-ключ из PEM.\n" +
                "Поддерживаются форматы BEGIN PRIVATE KEY " +
                "и BEGIN RSA PRIVATE KEY.\n" +
                $"Файл: {keyPath}\n" +
                $"Причина: {ex.Message}",
                ex);
        }
    }

    private static string ValidateManifestKey(
        JsonObject manifest,
        RSA privateRsa,
        byte[] privatePublicDer)
    {
        string privateKeyId =
            CalculateExtensionId(privatePublicDer);

        // Если manifest.key отсутствует, используем публичную
        // часть указанного закрытого ключа.
        if (manifest["key"] == null)
        {
            Console.WriteLine(
                "В manifest.json отсутствует key. " +
                "Публичный ключ будет добавлен автоматически.");

            manifest["key"] =
                Convert.ToBase64String(privatePublicDer);

            return privateKeyId;
        }

        string manifestKeyBase64;

        try
        {
            manifestKeyBase64 =
                manifest["key"]!.GetValue<string>();
        }
        catch
        {
            throw new InvalidDataException(
                "Поле key в manifest.json должно быть строкой Base64.");
        }

        if (string.IsNullOrWhiteSpace(manifestKeyBase64))
        {
            throw new InvalidDataException(
                "Поле key в manifest.json пустое.");
        }

        byte[] manifestPublicDer;

        try
        {
            manifestPublicDer =
                Convert.FromBase64String(manifestKeyBase64);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException(
                "Поле key в manifest.json содержит некорректный Base64.",
                ex);
        }

        using RSA manifestRsa = RSA.Create();

        try
        {
            manifestRsa.ImportSubjectPublicKeyInfo(
                manifestPublicDer,
                out int bytesRead);

            if (bytesRead != manifestPublicDer.Length)
            {
                throw new CryptographicException(
                    "После публичного ключа обнаружены лишние данные.");
            }
        }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                "Не удалось импортировать публичный ключ из manifest.json. " +
                "Ожидается RSA SubjectPublicKeyInfo в Base64.\n" +
                $"Причина: {ex.Message}",
                ex);
        }

        RSAParameters manifestParameters =
            manifestRsa.ExportParameters(false);

        RSAParameters privateParameters =
            privateRsa.ExportParameters(false);

        if (manifestParameters.Modulus == null ||
            manifestParameters.Exponent == null ||
            privateParameters.Modulus == null ||
            privateParameters.Exponent == null)
        {
            throw new CryptographicException(
                "Не удалось получить параметры RSA-ключей.");
        }

        bool sameModulus =
            NormalizeBigInteger(manifestParameters.Modulus)
                .SequenceEqual(
                    NormalizeBigInteger(privateParameters.Modulus));

        bool sameExponent =
            NormalizeBigInteger(manifestParameters.Exponent)
                .SequenceEqual(
                    NormalizeBigInteger(privateParameters.Exponent));

        string manifestId =
            CalculateExtensionId(manifestPublicDer);

        bool sameId =
            string.Equals(
                manifestId,
                privateKeyId,
                StringComparison.OrdinalIgnoreCase);

        Console.WriteLine();
        Console.WriteLine("Проверка ключей:");
        Console.WriteLine($"  ID из manifest.json: {manifestId}");
        Console.WriteLine($"  ID из PrivateKeyPath: {privateKeyId}");
        Console.WriteLine($"  RSA Modulus совпадает: {sameModulus}");
        Console.WriteLine($"  RSA Exponent совпадает: {sameExponent}");
        Console.WriteLine($"  ID совпадает: {sameId}");

        if (!sameModulus || !sameExponent || !sameId)
        {
            throw new InvalidOperationException(
                "Публичный ключ в manifest.json не соответствует " +
                "закрытому ключу из PrivateKeyPath.\n\n" +
                $"ID из manifest.json: {manifestId}\n" +
                $"ID из PEM: {privateKeyId}\n\n" +
                "Указанный PEM не является парным ключом этого расширения. " +
                "Для сохранения прежнего ID необходимо использовать " +
                "исходный закрытый ключ расширения.");
        }

        Console.WriteLine("RSA-ключи совпадают.");
        Console.WriteLine();

        return privateKeyId;
    }

    private static byte[] NormalizeBigInteger(byte[] value)
    {
        int index = 0;

        while (index < value.Length - 1 && value[index] == 0)
        {
            index++;
        }

        return value[index..];
    }

    private static string CalculateExtensionId(byte[] publicKeyDer)
    {
        byte[] hash = SHA256.HashData(publicKeyDer);

        var result = new StringBuilder(32);

        for (int i = 0; i < 16; i++)
        {
            result.Append((char)('a' + (hash[i] >> 4)));
            result.Append((char)('a' + (hash[i] & 0x0F)));
        }

        return result.ToString();
    }

    private static void PackExtension(
        string edgePath,
        string sourcePath,
        string keyPath)
    {
        Console.WriteLine("Упаковка CRX...");

        string tempProfile = Path.Combine(
            Path.GetTempPath(),
            "EdgeExtensionPack_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempProfile);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = edgePath,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add(
                "--pack-extension=" + sourcePath);

            startInfo.ArgumentList.Add(
                "--pack-extension-key=" + keyPath);

            startInfo.ArgumentList.Add(
                "--user-data-dir=" + tempProfile);

            startInfo.ArgumentList.Add("--no-first-run");
            startInfo.ArgumentList.Add("--no-default-browser-check");

            using Process? process = Process.Start(startInfo);

            if (process == null)
            {
                throw new InvalidOperationException(
                    "Не удалось запустить Edge для упаковки CRX.");
            }

            if (!process.WaitForExit(60000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // Игнорируем ошибку завершения.
                }

                throw new TimeoutException(
                    "Edge не завершил упаковку CRX за 60 секунд.");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Edge завершил упаковку CRX с ошибкой.\n" +
                    $"Код завершения: {process.ExitCode}");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempProfile))
                {
                    Directory.Delete(tempProfile, true);
                }
            }
            catch
            {
                // Временный профиль можно удалить вручную.
            }
        }
    }

    private static void ValidateCrxFile(string crxPath)
    {
        using FileStream stream = File.OpenRead(crxPath);

        if (stream.Length < 8)
        {
            throw new InvalidDataException(
                "Созданный CRX-файл слишком мал или повреждён.");
        }

        byte[] header = new byte[8];

        int bytesRead = stream.Read(
            header,
            0,
            header.Length);

        if (bytesRead != 8)
        {
            throw new InvalidDataException(
                "Не удалось прочитать заголовок CRX.");
        }

        string magic = Encoding.ASCII.GetString(
            header,
            0,
            4);

        uint crxVersion = BitConverter.ToUInt32(
            header,
            4);

        if (magic != "Cr24")
        {
            throw new InvalidDataException(
                "Созданный файл не является CRX.");
        }

        if (crxVersion != 3)
        {
            throw new InvalidDataException(
                $"Ожидался CRX3, но получен формат CRX{crxVersion}.");
        }
    }

    private static void WriteUpdateManifest(
        string xmlPath,
        string extensionId,
        string version,
        string crxUri)
    {
        XNamespace ns =
            "http://www.google.com/update2/response";

        var document = new XDocument(
            new XElement(
                ns + "gupdate",
                new XAttribute("protocol", "2.0"),

                new XElement(
                    ns + "app",
                    new XAttribute("appid", extensionId),

                    new XElement(
                        ns + "updatecheck",
                        new XAttribute("codebase", crxUri),
                        new XAttribute("version", version)))));

        document.Save(xmlPath);
    }

    private static void RegisterForceInstallPolicy(
        string extensionId,
        string updateManifestUri)
    {
        using RegistryKey key =
            Registry.CurrentUser.CreateSubKey(PolicyRegistryPath)
            ?? throw new InvalidOperationException(
                "Не удалось открыть раздел политик Microsoft Edge в HKCU.");

        string policyValue =
            extensionId + ";" + updateManifestUri;

        string? existingValueName = null;

        foreach (string valueName in key.GetValueNames())
        {
            string? existingData =
                key.GetValue(valueName) as string;

            if (string.IsNullOrWhiteSpace(existingData))
            {
                continue;
            }

            string existingId =
                existingData.Split(';', 2)[0];

            if (string.Equals(
                existingId,
                extensionId,
                StringComparison.OrdinalIgnoreCase))
            {
                existingValueName = valueName;
                break;
            }
        }

        if (existingValueName == null)
        {
            int index = 1;

            while (key.GetValue(index.ToString()) != null)
            {
                index++;
            }

            existingValueName = index.ToString();
        }

        key.SetValue(
            existingValueName,
            policyValue,
            RegistryValueKind.String);

        Console.WriteLine(
            $"Политика записана: {existingValueName} = {policyValue}");
    }

    private static void CopyDirectory(
        string source,
        string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (string file in Directory.GetFiles(source))
        {
            string targetFile = Path.Combine(
                destination,
                Path.GetFileName(file));

            File.Copy(
                file,
                targetFile,
                true);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            string targetDirectory = Path.Combine(
                destination,
                Path.GetFileName(directory));

            CopyDirectory(
                directory,
                targetDirectory);
        }
    }

    private static string FindEdgeExecutable(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string fullPath = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(
                    configuredPath.Trim().Trim('"')));

            if (File.Exists(fullPath))
            {
                return fullPath;
            }

            throw new FileNotFoundException(
                "EdgeExecutablePath указан неверно.",
                fullPath);
        }

        var candidates = new List<string>();

        string programFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);

        string programFilesX86 = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFilesX86);

        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            candidates.Add(Path.Combine(
                programFilesX86,
                "Microsoft",
                "Edge",
                "Application",
                "msedge.exe"));
        }

        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(Path.Combine(
                programFiles,
                "Microsoft",
                "Edge",
                "Application",
                "msedge.exe"));
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(
                localAppData,
                "Microsoft",
                "Edge",
                "Application",
                "msedge.exe"));
        }

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        using RegistryKey? appPaths =
            Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe");

        string? registryPath =
            appPaths?.GetValue(null) as string;

        if (!string.IsNullOrWhiteSpace(registryPath))
        {
            registryPath = registryPath.Trim().Trim('"');

            if (File.Exists(registryPath))
            {
                return registryPath;
            }
        }

        throw new FileNotFoundException(
            "Не удалось найти msedge.exe. " +
            "Укажите EdgeExecutablePath в config.json.");
    }

    private static bool IsEdgeRunning()
    {
        Process[] processes =
            Process.GetProcessesByName("msedge");

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool IsDomainJoined()
    {
        IntPtr buffer = IntPtr.Zero;

        try
        {
            int result = NetGetJoinInformation(
                null,
                out buffer,
                out NetJoinStatus status);

            if (result != 0)
            {
                return false;
            }

            return status == NetJoinStatus.NetSetupDomainName;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                NetApiBufferFree(buffer);
            }
        }
    }

    private enum NetJoinStatus
    {
        NetSetupUnknownStatus = 0,
        NetSetupUnjoined = 1,
        NetSetupWorkgroupName = 2,
        NetSetupDomainName = 3
    }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(
        string? server,
        out IntPtr nameBuffer,
        out NetJoinStatus bufferType);

    [DllImport("Netapi32.dll")]
    private static extern int NetApiBufferFree(
        IntPtr buffer);

    private sealed class AppConfig
    {
        public string EdgeExecutablePath { get; set; } = "";

        public bool OpenExtensionsPage { get; set; } = true;

        public List<ExtensionConfig> Extensions { get; set; } = [];
    }

    private sealed class ExtensionConfig
    {
        public string Path { get; set; } = "";

        public string PrivateKeyPath { get; set; } = "";
    }
}