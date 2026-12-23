
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using Condition = System.Windows.Automation.Condition;

namespace EdgeExtensionLoader;

internal static class Program
{
    private const int SW_RESTORE = 9;

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_L = 0x4C;
    private const ushort VK_RETURN = 0x0D;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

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
            try { Console.ReadKey(true); } catch { }
        }
    }

    private static void Run()
    {
        PrintHeader();

        string configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
        if (!File.Exists(configPath))
        {
            CreateDefaultConfig(configPath);
            Console.WriteLine("config.json не найден. Создан шаблон:");
            Console.WriteLine(configPath);
            Console.WriteLine("Укажи путь к .crx и запусти программу повторно.");
            return;
        }

        AppConfig config = LoadConfig(configPath);
        if (config.Extensions == null || config.Extensions.Count == 0)
            throw new InvalidDataException("В config.json не указано ни одного расширения.");

        string edgePath = FindEdgeExecutable(config.EdgeExecutablePath ?? string.Empty);
        Console.WriteLine($"Microsoft Edge: {edgePath}");

        CloseEdgeIfRunning();

        Console.WriteLine();
        Console.WriteLine("Запускаю Microsoft Edge...");
        Process? edgeProcess = Process.Start(new ProcessStartInfo
        {
            FileName = edgePath,
            UseShellExecute = true
        });

        if (edgeProcess == null)
        {
            throw new InvalidOperationException(
                "Не удалось запустить Microsoft Edge.");
        }

        edgeProcess.Dispose();

        IntPtr edgeHwnd = WaitForEdgeWindow(30000);
        if (edgeHwnd == IntPtr.Zero)
            throw new TimeoutException("Не удалось обнаружить главное окно Microsoft Edge.");

        NavigateEdgeToExtensions(edgeHwnd);
        AutomationElement edgeRoot = AutomationElement.FromHandle(edgeHwnd);

        if (!WaitForExtensionsPage(edgeRoot, 15000))
        {
            Console.WriteLine("Не удалось подтвердить загрузку страницы по дереву UI Automation.");
            Console.WriteLine("Продолжаю проверку переключателей...");
        }
        else
        {
            Console.WriteLine("Страница edge://extensions/ загружена.");
        }

        EnsureDeveloperModeEnabled(edgeRoot);
        EnsureOtherStoresEnabled(edgeRoot);

        foreach (ExtensionConfig extension in config.Extensions)
        {
            InstallCrx(extension, edgeHwnd, edgeRoot);
        }

        Console.WriteLine();
        Console.WriteLine("========================================");
        Console.WriteLine("Операция завершена.");
        Console.WriteLine("========================================");

        if (config.OpenExtensionsPage)
        {
            SetForegroundWindow(edgeHwnd);
            Console.WriteLine("Edge оставлен открытым на странице расширений.");
        }
    }

    private static void PrintHeader()
    {
        Console.WriteLine("========================================");
        Console.WriteLine("       EDGE EXTENSION INSTALLER");
        Console.WriteLine("========================================");
        Console.WriteLine();
    }

    private static AppConfig LoadConfig(string path)
    {
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
                   ?? throw new InvalidDataException("Не удалось прочитать config.json.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Ошибка JSON в config.json: {ex.Message}\n" +
                "Для Windows-путей используй прямые слеши, например E:/Extensions/plugin.crx.", ex);
        }
    }

    private static void CreateDefaultConfig(string path)
    {
        var config = new AppConfig
        {
            EdgeExecutablePath = "",
            OpenExtensionsPage = true,
            Extensions = new List<ExtensionConfig>
            {
                new() { Path = "E:/Extensions/plugin.crx" }
            }
        };

        File.WriteAllText(path,
            JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
    }

    private static string FindEdgeExecutable(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"')));
            if (File.Exists(fullPath)) return fullPath;
            throw new FileNotFoundException("EdgeExecutablePath указан неверно.", fullPath);
        }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] candidates =
        {
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(local, "Microsoft", "Edge", "Application", "msedge.exe")
        };

        string? found = candidates.FirstOrDefault(File.Exists);
        return found ?? throw new FileNotFoundException(
            "Не удалось найти msedge.exe. Укажи EdgeExecutablePath в config.json.");
    }

    private static void CloseEdgeIfRunning()
    {
        Process[] processes = Process.GetProcessesByName("msedge");
        if (processes.Length == 0) return;

        Console.WriteLine("Обнаружен запущенный Microsoft Edge.");
        Console.Write("Закрыть Edge и продолжить? [Y/N]: ");
        string? answer = Console.ReadLine()?.Trim();

        if (!string.Equals(answer, "Y", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(answer, "Д", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Process p in processes) p.Dispose();
            throw new OperationCanceledException("Операция отменена. Edge не закрывался.");
        }

        foreach (Process process in processes)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Не удалось завершить процесс Edge (PID {process.Id}): {ex.Message}", ex);
            }
            finally
            {
                process.Dispose();
            }
        }

        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 15000)
        {
            Process[] remaining = Process.GetProcessesByName("msedge");
            bool stillRunning = remaining.Length > 0;
            foreach (Process item in remaining) item.Dispose();
            if (!stillRunning)
            {
                Console.WriteLine("Все процессы Edge закрыты.");
                return;
            }
            Thread.Sleep(250);
        }

        throw new TimeoutException("Процессы Edge не завершились за 15 секунд.");
    }

    private static IntPtr WaitForEdgeWindow(int timeoutMs)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            foreach (Process process in Process.GetProcessesByName("msedge"))
            {
                using (process)
                {
                    try
                    {
                        process.Refresh();
                        if (process.MainWindowHandle != IntPtr.Zero)
                            return process.MainWindowHandle;
                    }
                    catch { }
                }
            }
            Thread.Sleep(250);
        }
        return IntPtr.Zero;
    }

    private static void NavigateEdgeToExtensions(IntPtr edgeHwnd)
    {
        Console.WriteLine("Принудительно открываю edge://extensions/...");
        ShowWindow(edgeHwnd, SW_RESTORE);
        SetForegroundWindow(edgeHwnd);
        Thread.Sleep(700);

        SendKeyChordCtrlL();
        Thread.Sleep(200);
        SendUnicodeText("edge://extensions/");
        Thread.Sleep(200);
        SendKey(VK_RETURN);
        Thread.Sleep(3000);
    }

    private static void SendKeyChordCtrlL()
    {
        SendKeyboardInputs(new[]
        {
            CreateKeyInput(VK_CONTROL, false),
            CreateKeyInput(VK_L, false),
            CreateKeyInput(VK_L, true),
            CreateKeyInput(VK_CONTROL, true)
        });
    }

    private static void SendKey(ushort key)
    {
        SendKeyboardInputs(new[]
        {
            CreateKeyInput(key, false),
            CreateKeyInput(key, true)
        });
    }

    private static INPUT CreateKeyInput(ushort key, bool keyUp)
    {
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = key,
                    wScan = 0,
                    dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static void SendUnicodeText(string value)
    {
        var inputs = new List<INPUT>(value.Length * 2);
        foreach (char ch in value)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = ch,
                        dwFlags = KEYEVENTF_UNICODE,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = ch,
                        dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            });
        }
        if (inputs.Count > 0) SendKeyboardInputs(inputs.ToArray());
    }

    private static void SendKeyboardInputs(INPUT[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            throw new InvalidOperationException("Windows не приняла клавиатурный ввод в Edge.");
    }

    private static bool WaitForExtensionsPage(AutomationElement edgeRoot, int timeoutMs)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            if (FindElement(edgeRoot, element => IsDeveloperModeLabel(SafeName(element), SafeAutomationId(element))) != null ||
                FindElement(edgeRoot, element => IsOtherStoresLabel(SafeName(element), SafeAutomationId(element))) != null)
                return true;
            Thread.Sleep(500);
        }
        return false;
    }

    private static void EnsureDeveloperModeEnabled(AutomationElement edgeRoot)
    {
        Console.WriteLine("Проверяю режим разработчика...");
        if (!EnsureToggleEnabled(edgeRoot, IsDeveloperModeLabel, "Developer mode", true, 12000))
        {
            PrintToggleDiagnostics(edgeRoot);
            throw new InvalidOperationException(
                "Не найден переключатель Developer mode. Диагностика элементов выведена выше.");
        }
    }

    private static void EnsureOtherStoresEnabled(AutomationElement edgeRoot)
    {
        Console.WriteLine("Проверяю разрешение расширений из других магазинов...");
        bool found = EnsureToggleEnabled(edgeRoot, IsOtherStoresLabel,
            "Allow extensions from other stores", false, 5000);

        if (!found)
        {
            Console.WriteLine("Переключатель сторонних магазинов на этой странице не найден.");
            Console.WriteLine("Для установки локального CRX этот переключатель не обязателен.");
        }
    }

    private static bool EnsureToggleEnabled(
        AutomationElement root,
        Func<string, string, bool> labelMatcher,
        string description,
        bool required,
        int timeoutMs)
    {
        Stopwatch timer = Stopwatch.StartNew();
        AutomationElement? element = null;

        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            element = FindElement(root, e =>
            {
                string name = SafeName(e);
                string automationId = SafeAutomationId(e);
                return labelMatcher(name, automationId) && HasTogglePattern(e);
            });

            if (element != null) break;
            Thread.Sleep(350);
        }

        if (element == null) return false;

        try
        {
            if (!element.TryGetCurrentPattern(TogglePattern.Pattern, out object patternObject))
            {
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out object invokeObject))
                {
                    ((InvokePattern)invokeObject).Invoke();
                    Thread.Sleep(1000);
                }
                else
                {
                    return !required;
                }
            }
            else
            {
                var toggle = (TogglePattern)patternObject;
                if (toggle.Current.ToggleState != ToggleState.On)
                {
                    toggle.Toggle();
                    Thread.Sleep(1200);
                }

                AutomationElement? refreshed = FindElement(root, e =>
                {
                    string name = SafeName(e);
                    string id = SafeAutomationId(e);
                    return labelMatcher(name, id) && HasTogglePattern(e);
                });

                if (refreshed != null &&
                    refreshed.TryGetCurrentPattern(TogglePattern.Pattern, out object refreshedPattern) &&
                    ((TogglePattern)refreshedPattern).Current.ToggleState == ToggleState.On)
                {
                    Console.WriteLine($"{description}: включено.");
                    return true;
                }

                Console.WriteLine($"{description}: состояние после переключения не подтверждено.");
                return !required;
            }

            Console.WriteLine($"{description}: команда переключения отправлена.");
            return true;
        }
        catch (ElementNotAvailableException)
        {
            Thread.Sleep(700);
            AutomationElement? refreshed = FindElement(root, e =>
            {
                string name = SafeName(e);
                string id = SafeAutomationId(e);
                return labelMatcher(name, id) && HasTogglePattern(e);
            });
            if (refreshed != null && refreshed.TryGetCurrentPattern(TogglePattern.Pattern, out object p) &&
                ((TogglePattern)p).Current.ToggleState == ToggleState.On)
                return true;
            return !required;
        }
    }

    private static bool IsDeveloperModeLabel(string name, string automationId)
    {
        return ContainsAny(name, "developer mode", "режим разработчика", "modo de desarrollador",
                   "mode développeur", "entwicklermodus", "modalità sviluppatore") ||
               automationId.Equals("devMode", StringComparison.OrdinalIgnoreCase) ||
               automationId.Contains("devMode", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOtherStoresLabel(string name, string automationId)
    {
        return ContainsAny(name,
                   "allow extensions from other stores",
                   "allow extensions from other sources",
                   "разрешить расширения из других магазинов",
                   "разрешить расширения из других источников",
                   "extensions from other stores",
                   "других магазинов") ||
               automationId.Contains("otherStore", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAny(string value, params string[] fragments)
    {
        return fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasTogglePattern(AutomationElement element)
    {
        try { return element.TryGetCurrentPattern(TogglePattern.Pattern, out _); }
        catch { return false; }
    }

    private static AutomationElement? FindElement(
        AutomationElement root,
        Func<AutomationElement, bool> predicate)
    {
        try
        {
            AutomationElementCollection elements = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            foreach (AutomationElement element in elements)
            {
                try
                {
                    if (predicate(element)) return element;
                }
                catch (ElementNotAvailableException) { }
                catch (InvalidOperationException) { }
            }
        }
        catch (ElementNotAvailableException) { }
        catch (InvalidOperationException) { }
        return null;
    }

    private static string SafeName(AutomationElement element)
    {
        try { return element.Current.Name ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeAutomationId(AutomationElement element)
    {
        try { return element.Current.AutomationId ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static void PrintToggleDiagnostics(AutomationElement root)
    {
        Console.WriteLine();
        Console.WriteLine("Доступные элементы интерфейса (переключатели и кнопки):");
        try
        {
            AutomationElementCollection elements = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            int printed = 0;
            foreach (AutomationElement element in elements)
            {
                if (printed >= 60) break;
                try
                {
                    ControlType type = element.Current.ControlType;
                    bool relevantType = type == ControlType.CheckBox || type == ControlType.Button ||
                                        type == ControlType.RadioButton;
                    bool toggle = HasTogglePattern(element);
                    string name = SafeName(element);
                    string id = SafeAutomationId(element);
                    if ((relevantType || toggle) && (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(id)))
                    {
                        Console.WriteLine($"  [{type.ProgrammaticName}] Name='{name}' AutomationId='{id}' Toggle={toggle}");
                        printed++;
                    }
                }
                catch { }
            }
            if (printed == 0) Console.WriteLine("  UI Automation не вернула доступных элементов.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Не удалось прочитать UI Automation tree: {ex.Message}");
        }
        Console.WriteLine();
    }

    private static void InstallCrx(ExtensionConfig extension, IntPtr edgeHwnd, AutomationElement edgeRoot)
    {
        if (string.IsNullOrWhiteSpace(extension.Path))
            throw new InvalidDataException("В конфигурации не указан Path расширения.");

        string crxPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(extension.Path));
        if (!File.Exists(crxPath))
            throw new FileNotFoundException("CRX-файл не найден.", crxPath);
        if (!string.Equals(Path.GetExtension(crxPath), ".crx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Ожидался файл .crx, получен: {crxPath}");

        string extensionName = ReadCrxExtensionName(crxPath);
        Console.WriteLine();
        Console.WriteLine($"Устанавливаю: {extensionName}");
        Console.WriteLine($"Файл: {crxPath}");

        NavigateEdgeToExtensions(edgeHwnd);
        Thread.Sleep(1000);

        string fileName = Path.GetFileName(crxPath);
        AutomationElement explorerFile = OpenExplorerAndFindFile(crxPath, fileName, 20000);
        DragFileToEdge(explorerFile, edgeHwnd);

        Console.WriteLine("CRX перетащен на страницу расширений. Ожидаю подтверждение...");
        if (ClickInstallConfirmation(edgeHwnd, 15000))
            Console.WriteLine("Подтверждение установки нажато.");
        else
            Console.WriteLine("Кнопка подтверждения не обнаружена; проверяю, появилось ли расширение автоматически.");

        if (WaitForInstalledExtension(edgeHwnd, extensionName, 15000))
            Console.WriteLine($"Расширение '{extensionName}' обнаружено на странице Edge.");
        else
            throw new TimeoutException(
                $"Не удалось подтвердить установку расширения '{extensionName}'. Проверь страницу edge://extensions/.");
    }

    private static string ReadCrxExtensionName(string crxPath)
    {
        using var file = new FileStream(crxPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < 12) throw new InvalidDataException("CRX-файл слишком короткий.");

        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        string magic = Encoding.ASCII.GetString(reader.ReadBytes(4));
        uint version = reader.ReadUInt32();
        uint headerSize = reader.ReadUInt32();

        if (magic != "Cr24") throw new InvalidDataException("Файл не имеет сигнатуру CRX (Cr24).");
        if (version != 3) throw new InvalidDataException($"Поддерживается CRX3. Обнаружена версия CRX{version}.");

        long zipOffset = 12L + headerSize;
        if (zipOffset < 12 || zipOffset >= file.Length)
            throw new InvalidDataException("Некорректный размер заголовка CRX3.");

        // ZIP читается из отдельного потока с нулевым началом.
        // Это исключает ошибку центрального каталога при ненулевом смещении CRX.
        file.Position = zipOffset;
        using var zipBytes = new MemoryStream();
        file.CopyTo(zipBytes);
        zipBytes.Position = 0;

        using var archive = new ZipArchive(zipBytes, ZipArchiveMode.Read, leaveOpen: false);
        ZipArchiveEntry manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("Внутри CRX отсутствует manifest.json.");

        using var manifestStream = manifestEntry.Open();
        using JsonDocument document = JsonDocument.Parse(manifestStream);
        if (!document.RootElement.TryGetProperty("name", out JsonElement nameElement))
            throw new InvalidDataException("В manifest.json отсутствует поле name.");

        string name = nameElement.GetString() ?? string.Empty;
        if (name.StartsWith("__MSG_", StringComparison.OrdinalIgnoreCase))
            return ResolveLocalizedName(archive, name) ?? name;
        return string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(crxPath) : name;
    }

    private static string? ResolveLocalizedName(ZipArchive archive, string messageName)
    {
        // Пытаемся получить локализованное имя из стандартного en/messages.json.
        string key = messageName.StartsWith("__MSG_", StringComparison.OrdinalIgnoreCase) &&
                     messageName.EndsWith("__", StringComparison.Ordinal)
            ? messageName.Substring(6, messageName.Length - 8)
            : messageName;

        ZipArchiveEntry? messages = archive.GetEntry("_locales/en/messages.json") ??
                                    archive.GetEntry("_locales/en_US/messages.json");
        if (messages == null) return null;
        try
        {
            using Stream stream = messages.Open();
            using JsonDocument doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty(key, out JsonElement item) &&
                item.TryGetProperty("message", out JsonElement value))
                return value.GetString();
        }
        catch { }
        return null;
    }

    private static AutomationElement OpenExplorerAndFindFile(string path, string fileName, int timeoutMs)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{path}\"",
            UseShellExecute = true
        });

        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            AutomationElement? found = FindExplorerFile(fileName);
            if (found != null)
            {
                try
                {
                    IntPtr hwnd = new(found.Current.NativeWindowHandle);
                    if (hwnd != IntPtr.Zero)
                    {
                        ShowWindow(hwnd, SW_RESTORE);
                        SetForegroundWindow(hwnd);
                    }
                    Thread.Sleep(500);
                    return found;
                }
                catch { }
            }
            Thread.Sleep(400);
        }

        throw new TimeoutException(
            $"Не удалось найти файл '{fileName}' в окне Проводника через UI Automation.");
    }

    private static AutomationElement? FindExplorerFile(string fileName)
    {
        try
        {
            AutomationElementCollection windows = AutomationElement.RootElement.FindAll(
                TreeScope.Children, Condition.TrueCondition);

            foreach (AutomationElement window in windows)
            {
                AutomationElement? item = FindElement(window, element =>
                {
                    string name = SafeName(element);
                    bool itemType = false;
                    try
                    {
                        ControlType type = element.Current.ControlType;
                        itemType = type == ControlType.ListItem || type == ControlType.DataItem;
                    }
                    catch { }
                    return itemType && name.Contains(fileName, StringComparison.OrdinalIgnoreCase);
                });

                if (item != null) return item;
            }
        }
        catch { }
        return null;
    }

    private static void DragFileToEdge(AutomationElement explorerFile, IntPtr edgeHwnd)
    {
        Point source;
        try
        {
            source = explorerFile.GetClickablePoint();
        }
        catch
        {
            Rect bounds = explorerFile.Current.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                throw new InvalidOperationException("Не удалось определить координаты CRX-файла в Проводнике.");
            source = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        }

        Point destination = GetEdgeDropPoint(edgeHwnd);

        SetForegroundWindow(new IntPtr(explorerFile.Current.NativeWindowHandle));
        Thread.Sleep(300);
        SetCursorPos((int)source.X, (int)source.Y);
        Thread.Sleep(250);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(250);

        const int steps = 18;
        for (int i = 1; i <= steps; i++)
        {
            int x = (int)(source.X + (destination.X - source.X) * i / steps);
            int y = (int)(source.Y + (destination.Y - source.Y) * i / steps);
            SetCursorPos(x, y);
            Thread.Sleep(35);
        }

        Thread.Sleep(500);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(700);
        SetForegroundWindow(edgeHwnd);
    }

    private static Point GetEdgeDropPoint(IntPtr edgeHwnd)
    {
        AutomationElement root = AutomationElement.FromHandle(edgeHwnd);
        AutomationElement? document = FindElement(root, element =>
        {
            try { return element.Current.ControlType == ControlType.Document; }
            catch { return false; }
        });

        if (document != null)
        {
            try
            {
                Rect rect = document.Current.BoundingRectangle;
                if (!rect.IsEmpty && rect.Width > 100 && rect.Height > 100)
                    return new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
            }
            catch { }
        }

        RECT windowRect;
        if (!GetWindowRect(edgeHwnd, out windowRect))
            throw new InvalidOperationException("Не удалось получить размеры окна Edge для перетаскивания.");

        int width = windowRect.Right - windowRect.Left;
        int height = windowRect.Bottom - windowRect.Top;
        return new Point(windowRect.Left + width / 2, windowRect.Top + (int)(height * 0.62));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private static bool ClickInstallConfirmation(IntPtr edgeHwnd, int timeoutMs)
    {
        string[] accepted =
        {
            "Add extension", "Добавить расширение", "Add", "Добавить",
            "Add to Microsoft Edge", "Добавить в Microsoft Edge"
        };

        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            AutomationElement? button = FindButtonByNames(accepted);
            if (button != null)
            {
                try
                {
                    if (button.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
                    {
                        ((InvokePattern)pattern).Invoke();
                        Thread.Sleep(1000);
                        return true;
                    }
                }
                catch (ElementNotAvailableException) { }
                catch (InvalidOperationException) { }
            }
            Thread.Sleep(400);
        }
        SetForegroundWindow(edgeHwnd);
        return false;
    }

    private static AutomationElement? FindButtonByNames(string[] acceptedNames)
    {
        try
        {
            AutomationElementCollection windows = AutomationElement.RootElement.FindAll(
                TreeScope.Children, Condition.TrueCondition);

            foreach (AutomationElement window in windows)
            {
                AutomationElement? button = FindElement(window, element =>
                {
                    try
                    {
                        if (element.Current.ControlType != ControlType.Button) return false;
                        string name = SafeName(element);
                        return acceptedNames.Any(candidate =>
                            name.Equals(candidate, StringComparison.OrdinalIgnoreCase));
                    }
                    catch { return false; }
                });
                if (button != null) return button;
            }
        }
        catch { }
        return null;
    }

    private static bool WaitForInstalledExtension(IntPtr edgeHwnd, string extensionName, int timeoutMs)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                AutomationElement root = AutomationElement.FromHandle(edgeHwnd);
                AutomationElement? nameElement = FindElement(root, element =>
                {
                    string name = SafeName(element);
                    return name.Contains(extensionName, StringComparison.OrdinalIgnoreCase);
                });

                if (nameElement != null)
                {
                    AutomationElement? removeButton = FindElement(root, element =>
                    {
                        try
                        {
                            if (element.Current.ControlType != ControlType.Button) return false;
                            string name = SafeName(element);
                            return ContainsAny(name, "remove", "удалить");
                        }
                        catch { return false; }
                    });

                    if (removeButton != null) return true;
                }
            }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(500);
        }
        return false;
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
