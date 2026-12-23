
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Automation;

namespace EdgeExtensionInstaller;

internal static class Program
{
    private static readonly string ConfigPath =
        Path.Combine(AppContext.BaseDirectory, "config.json");

    private static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        try
        {
            Run();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("\nОШИБКА:");
            Console.WriteLine(ex.Message);
            Console.ResetColor();
        }

        Console.WriteLine("\nНажмите любую клавишу для выхода...");
        Console.ReadKey(true);
    }

    private static void Run()
    {
        PrintHeader();

        AppConfig config = LoadConfig();

        if (config.Extensions.Count == 0)
            throw new Exception("В config.json не указано расширение.");

        string edgePath = FindEdge(config.EdgeExecutablePath);

        Console.WriteLine($"Edge: {edgePath}");

        foreach (var extension in config.Extensions)
        {
            if (string.IsNullOrWhiteSpace(extension.Path))
                throw new Exception("Не указан путь к CRX.");

            string crxPath = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(extension.Path));

            if (!File.Exists(crxPath))
                throw new FileNotFoundException(
                    "CRX-файл не найден.", crxPath);

            string extensionName = ReadExtensionName(crxPath);

            Console.WriteLine($"\nРасширение: {extensionName}");
            Console.WriteLine($"CRX: {crxPath}");

            CloseEdgeIfRunning();

            InstallExtension(edgePath, crxPath, extensionName);
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n========================================");
        Console.WriteLine("УСТАНОВКА ЗАВЕРШЕНА");
        Console.WriteLine("========================================");
        Console.ResetColor();
    }

    private static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("========================================");
        Console.WriteLine("       EDGE EXTENSION INSTALLER");
        Console.WriteLine("========================================");
        Console.ResetColor();
        Console.WriteLine();
    }

    private static AppConfig LoadConfig()
    {
        if (!File.Exists(ConfigPath))
            throw new FileNotFoundException(
                "config.json не найден.", ConfigPath);

        string json = File.ReadAllText(ConfigPath);

        return JsonSerializer.Deserialize<AppConfig>(
            json,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            }) ?? throw new Exception("Ошибка чтения config.json.");
    }

    private static string FindEdge(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string path = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(configuredPath));

            if (!File.Exists(path))
                throw new FileNotFoundException(
                    "Указанный EdgeExecutablePath не существует.", path);

            return path;
        }

        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "Edge", "Application", "msedge.exe"),

            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFiles),
                "Microsoft", "Edge", "Application", "msedge.exe"),

            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Edge", "Application", "msedge.exe")
        };

        return candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(
                "Не удалось найти Microsoft Edge.");
    }

    // --------------------------------------------------
    // ЗАКРЫТИЕ EDGE
    // --------------------------------------------------

    private static void CloseEdgeIfRunning()
    {
        Process[] processes = Process.GetProcessesByName("msedge");

        if (processes.Length == 0)
            return;

        Console.ForegroundColor = ConsoleColor.Yellow;

        Console.WriteLine();
        Console.WriteLine("Обнаружены запущенные процессы Microsoft Edge.");
        Console.WriteLine();
        Console.WriteLine("Для установки необходимо закрыть браузер.");
        Console.WriteLine(
            "При подтверждении ВСЕ процессы Edge будут завершены.");
        Console.WriteLine();

        Console.ResetColor();

        while (true)
        {
            Console.Write("Закрыть Edge и продолжить? [Y/N]: ");

            ConsoleKey key = Console.ReadKey(true).Key;

            if (key == ConsoleKey.N)
            {
                throw new OperationCanceledException(
                    "Пользователь отменил установку.");
            }

            if (key == ConsoleKey.Y)
                break;
        }

        Console.WriteLine("\nЗавершение процессов Edge...");

        foreach (Process process in processes)
        {
            try
            {
                Console.WriteLine(
                    $"PID {process.Id}: завершение...");

                process.Kill(true);
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"Не удалось завершить процесс Edge PID {process.Id}. " +
                    "Возможно, процесс запущен с другими правами.\n" +
                    ex.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            if (Process.GetProcessesByName("msedge").Length == 0)
                return;

            Thread.Sleep(250);
        }

        throw new TimeoutException(
            "Не все процессы Edge завершились.");
    }

    // --------------------------------------------------
    // УСТАНОВКА
    // --------------------------------------------------

    private static void InstallExtension(
        string edgePath,
        string crxPath,
        string extensionName)
    {
        Console.WriteLine("\nЗапуск Microsoft Edge...");

        using Process edge = Process.Start(new ProcessStartInfo
        {
            FileName = edgePath,
            Arguments = "edge://extensions/",
            UseShellExecute = true
        }) ?? throw new Exception("Не удалось запустить Edge.");

        AutomationElement edgeWindow =
            WaitForEdgeWindow(edge);

        Console.WriteLine("Открыта страница расширений.");

        Thread.Sleep(2000);

        EnableDeveloperMode(edgeWindow);

        Console.WriteLine("Developer Mode активирован.");

        // Открываем Проводник с выделенным CRX.
        Console.WriteLine("Открываю Проводник...");

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{crxPath}\"",
            UseShellExecute = true
        });

        AutomationElement explorerWindow =
            WaitForExplorerFile(Path.GetFileName(crxPath));

        Console.WriteLine("CRX найден в Проводнике.");

        // Настоящее перетаскивание файла мышью.
        DragFileToEdge(explorerWindow, edgeWindow, crxPath);

        Console.WriteLine("Файл передан Edge.");

        // Обработка стандартного диалога установки.
        if (!ConfirmInstallation(edgeWindow))
        {
            throw new Exception(
                "Не удалось обнаружить или подтвердить диалог установки. " +
                "Проверьте окно Edge.");
        }

        Console.WriteLine("Подтверждение установки выполнено.");

        // Даём Edge время обновить список расширений.
        Thread.Sleep(3000);

        if (!VerifyExtension(edgeWindow, extensionName))
        {
            throw new Exception(
                "Не удалось подтвердить появление расширения в Edge. " +
                "Установка не считается успешной.");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"Установлено: {extensionName}");
        Console.ResetColor();
    }

    // --------------------------------------------------
    // WINDOWS UI AUTOMATION
    // --------------------------------------------------

    private static AutomationElement WaitForEdgeWindow(Process process)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);

        while (DateTime.UtcNow < deadline)
        {
            process.Refresh();

            if (process.MainWindowHandle != IntPtr.Zero)
            {
                try
                {
                    return AutomationElement.FromHandle(
                        process.MainWindowHandle);
                }
                catch
                {
                    // Окно ещё не готово.
                }
            }

            Thread.Sleep(500);
        }

        throw new TimeoutException(
            "Не удалось получить окно Edge.");
    }

    private static void EnableDeveloperMode(
        AutomationElement edgeWindow)
    {
        AutomationElement? toggle = FindElement(
            edgeWindow,
            new[]
            {
                "Developer mode",
                "Режим разработчика"
            });

        if (toggle == null)
            throw new Exception(
                "Не найден переключатель Developer Mode. " +
                "Возможно, интерфейс Edge изменился.");

        try
        {
            if (toggle.TryGetCurrentPattern(
                TogglePattern.Pattern,
                out object pattern))
            {
                var togglePattern = (TogglePattern)pattern;

                if (togglePattern.Current.ToggleState !=
                    ToggleState.On)
                {
                    togglePattern.Toggle();
                }

                return;
            }

            if (toggle.TryGetCurrentPattern(
                InvokePattern.Pattern,
                out object invoke))
            {
                ((InvokePattern)invoke).Invoke();
                return;
            }
        }
        catch (Exception ex)
        {
            throw new Exception(
                "Не удалось переключить Developer Mode: " +
                ex.Message);
        }

        throw new Exception(
            "Переключатель Developer Mode не поддерживает " +
            "Toggle или Invoke.");
    }

    private static AutomationElement? FindElement(
        AutomationElement root,
        string[] names)
    {
        try
        {
            var elements = root.FindAll(
                TreeScope.Descendants,
                Condition.TrueCondition);

            foreach (AutomationElement element in elements)
            {
                string name = element.Current.Name ?? "";

                if (names.Any(n =>
                    name.Contains(
                        n,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    return element;
                }
            }
        }
        catch
        {
            // UI может обновляться во время поиска.
        }

        return null;
    }

    private static AutomationElement WaitForExplorerFile(
        string fileName)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(25);

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var elements = AutomationElement.RootElement.FindAll(
                    TreeScope.Descendants,
                    Condition.TrueCondition);

                foreach (AutomationElement element in elements)
                {
                    if (element.Current.Name.Equals(
                        fileName,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        ControlType type =
                            element.Current.ControlType;

                        if (type == ControlType.ListItem ||
                            type == ControlType.DataItem)
                        {
                            return element;
                        }
                    }
                }
            }
            catch
            {
                // Повторяем поиск.
            }

            Thread.Sleep(500);
        }

        throw new TimeoutException(
            "Не удалось найти CRX в окне Проводника.");
    }

    // --------------------------------------------------
    // DRAG & DROP
    // --------------------------------------------------

    private static void DragFileToEdge(
        AutomationElement fileElement,
        AutomationElement edgeWindow,
        string crxPath)
    {
        System.Windows.Rect fileRect =
            fileElement.Current.BoundingRectangle;

        System.Windows.Rect edgeRect =
            edgeWindow.Current.BoundingRectangle;

        if (fileRect.IsEmpty || edgeRect.IsEmpty)
            throw new Exception(
                "Не удалось получить координаты окон.");

        int startX = (int)(fileRect.Left + fileRect.Width / 2);
        int startY = (int)(fileRect.Top + fileRect.Height / 2);

        // Цель находится в центральной части страницы,
        // ниже адресной строки браузера.
        int endX = (int)(edgeRect.Left + edgeRect.Width / 2);
        int endY = (int)(edgeRect.Top + edgeRect.Height * 0.65);

        if (fileRect.Width <= 0 || fileRect.Height <= 0)
            throw new Exception(
                "CRX не отображается в Проводнике.");

        if (!SetCursorPos(startX, startY))
            throw new Exception("Не удалось установить курсор.");

        Thread.Sleep(300);

        // Зажимаем левую кнопку.
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);

        Thread.Sleep(300);

        // Перемещение с промежуточными точками.
        const int steps = 30;

        for (int i = 1; i <= steps; i++)
        {
            int x = startX + (endX - startX) * i / steps;
            int y = startY + (endY - startY) * i / steps;

            SetCursorPos(x, y);
            Thread.Sleep(20);
        }

        Thread.Sleep(1000);

        // Отпускаем кнопку мыши.
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);

        Thread.Sleep(1500);
    }

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(
        uint flags,
        uint dx,
        uint dy,
        uint data,
        UIntPtr extraInfo);

    // --------------------------------------------------
    // CONFIRMATION
    // --------------------------------------------------

    private static bool ConfirmInstallation(
        AutomationElement edgeWindow)
    {
        string[] buttonNames =
        {
            "Add extension",
            "Добавить расширение",
            "Add",
            "Добавить"
        };

        DateTime deadline = DateTime.UtcNow.AddSeconds(20);

        while (DateTime.UtcNow < deadline)
        {
            AutomationElement? button =
                FindElement(edgeWindow, buttonNames);

            if (button != null)
            {
                try
                {
                    if (button.TryGetCurrentPattern(
                        InvokePattern.Pattern,
                        out object pattern))
                    {
                        ((InvokePattern)pattern).Invoke();
                        return true;
                    }
                }
                catch
                {
                    // Продолжаем ожидание.
                }
            }

            Thread.Sleep(500);
        }

        return false;
    }

    // --------------------------------------------------
    // VERIFICATION
    // --------------------------------------------------

    private static bool VerifyExtension(
        AutomationElement edgeWindow,
        string extensionName)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var elements = edgeWindow.FindAll(
                    TreeScope.Descendants,
                    Condition.TrueCondition);

                foreach (AutomationElement element in elements)
                {
                    string name = element.Current.Name ?? "";

                    if (name.Contains(
                        extensionName,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Повторяем проверку.
            }

            Thread.Sleep(1000);
        }

        return false;
    }

    // --------------------------------------------------
    // CRX VALIDATION AND NAME
    // --------------------------------------------------


    static string ReadExtensionName(string crxPath)
    {
        using var fs = new FileStream(crxPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        using var reader = new BinaryReader(fs);

        // CRX3: magic (4 bytes), version (4 bytes), header size (4 bytes).
        if (fs.Length < 12)
            throw new InvalidDataException("CRX-файл слишком короткий.");

        var magic = reader.ReadBytes(4);

        if (System.Text.Encoding.ASCII.GetString(magic) != "Cr24")
            throw new InvalidDataException("Файл не является CRX.");

        uint version = reader.ReadUInt32();
        uint headerSize = reader.ReadUInt32();

        if (version != 3)
            throw new InvalidDataException($"Поддерживается CRX3. Обнаружена версия: {version}.");

        long zipOffset = 12L + headerSize;

        if (zipOffset >= fs.Length)
            throw new InvalidDataException("Некорректный размер заголовка CRX.");

        // Создаём отдельный поток, начинающийся непосредственно с ZIP-данных.
        using var zipStream = new MemoryStream();

        fs.Position = zipOffset;
        fs.CopyTo(zipStream);
        zipStream.Position = 0;

        using var archive = new System.IO.Compression.ZipArchive(
            zipStream,
            System.IO.Compression.ZipArchiveMode.Read,
            leaveOpen: false);

        var manifestEntry = archive.GetEntry("manifest.json");

        if (manifestEntry == null)
            throw new InvalidDataException("В CRX отсутствует manifest.json.");

        using var manifestStream = manifestEntry.Open();

        using var document = System.Text.Json.JsonDocument.Parse(manifestStream);

        var root = document.RootElement;

        if (!root.TryGetProperty("name", out var name))
            throw new InvalidDataException("В manifest.json отсутствует поле name.");

        return name.GetString() ?? "Неизвестное расширение";
    }


    private sealed class AppConfig
    {
        public string EdgeExecutablePath { get; set; } = "";

        public bool OpenExtensionsPage { get; set; } = true;

        public List<ExtensionConfig> Extensions { get; set; } = new();
    }

    private sealed class ExtensionConfig
    {
        public string Path { get; set; } = "";
    }
}
