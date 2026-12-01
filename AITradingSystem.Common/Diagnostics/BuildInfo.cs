using System.Reflection;
using System.Security.Cryptography;

namespace AITradingSystem.Common.Diagnostics;

/// <summary>
/// Phase 2.6 / 3.1: идентичность бинарников прогона.
///
/// Логи 28–29.11 не позволяли связать runtime с checkout: config hash был, build hash отсутствовал.
/// Здесь считается стабильный отпечаток фактически загруженных сборок приложения — его пишут
/// в стартовую шапку каждого канала (<see cref="Logging.RunHeaderLog"/>) и в каждую запись E1
/// (<c>build_hash</c>), чтобы soak был атрибутируем без ручного сопоставления файлов.
///
/// Это НЕ git-commit: одинаковый commit при разной сборке даёт разные бинарники. Совпадение
/// build hash между прогонами означает «те же самые байты кода», несовпадение — «версия менялась,
/// сравнивать бакеты решений нельзя».
/// </summary>
public static class BuildInfo
{
    private static readonly Lazy<string> LazyHash = new(ComputeHash);
    private static readonly Lazy<string> LazyVersion = new(ComputeVersion);

    /// <summary>Короткий SHA-256 наборов байтов сборок приложения (16 hex).</summary>
    public static string Hash => LazyHash.Value;

    /// <summary>InformationalVersion ведущей сборки (обычно содержит версию и commit из CI).</summary>
    public static string Version => LazyVersion.Value;

    /// <summary>Момент старта процесса (UTC) — граница прогона для шапки и heartbeat.</summary>
    public static DateTime ProcessStartUtc { get; } = DateTime.UtcNow;

    /// <summary>Идентификатор процесса: различает рестарты внутри одного суточного файла логов.</summary>
    public static int ProcessId => Environment.ProcessId;

    /// <summary>
    /// Сборки, которые определяют поведение торговой системы. Порядок фиксирован —
    /// хэш не должен зависеть от порядка загрузки типов.
    /// </summary>
    private static readonly string[] AssemblyNames =
    {
        "AITradingSystem.Common",
        "AITradingSystem.Core",
        "AITradingSystem.Data",
        "AITradingSystem.Services",
        "AITradingSystem.UI"
    };

    private static string ComputeHash()
    {
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var covered = 0;

            foreach (var name in AssemblyNames)
            {
                Assembly? assembly;
                try { assembly = Assembly.Load(name); }
                catch { continue; } // сборка не используется в этом хосте (например, UI в тестах)

                var path = assembly.Location;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    // Single-file publish: Location пустой — падаем на MVID ниже.
                    using var stream = File.OpenRead(path);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        sha.AppendData(buffer, 0, read);
                    covered++;
                }
                else
                {
                    sha.AppendData(System.Text.Encoding.UTF8.GetBytes(
                        assembly.ManifestModule.ModuleVersionId.ToString("N")));
                    covered++;
                }
            }

            if (covered == 0)
                return "unknown";

            return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
        }
        catch
        {
            // Телеметрия не имеет права ронять запуск.
            return "unknown";
        }
    }

    private static string ComputeVersion()
    {
        try
        {
            var assembly = Assembly.Load("AITradingSystem.Common");
            var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info)) return info!;
            return assembly.GetName().Version?.ToString() ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }
}
