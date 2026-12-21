using System;
using System.Diagnostics;
using System.Globalization;
using AITradingSystem.Common.Logging;

namespace AITradingSystem.Services.AI;

/// <summary>
/// Blocker 11: инструментация нативных аллокаций по фазам загрузки модели.
/// Working set/private bytes процесса включают нативные арены llama.cpp и Vulkan staging,
/// которых не видно в GC-куче. Замеряя границы «до весов → после весов → после контекста»,
/// получаем фактическую стоимость каждой фазы, а не одну общую ступень «непонятно откуда».
/// Ступень на первом инференсе после этого — только inference-time аллокации (граф/арены).
/// </summary>
public static class NativeMemoryProbe
{
    public readonly record struct MemorySnapshot(double WorkingSetMb, double PrivateMb, double GcHeapMb, DateTime AtUtc)
    {
        public double NativeMb => Math.Max(0d, PrivateMb - GcHeapMb);
    }

    /// <summary>Снимок памяти процесса. Не бросает: при отказе счётчиков возвращает нули.</summary>
    public static MemorySnapshot Capture()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            p.Refresh();
            return new MemorySnapshot(
                p.WorkingSet64 / 1048576.0,
                p.PrivateMemorySize64 / 1048576.0,
                GC.GetTotalMemory(forceFullCollection: false) / 1048576.0,
                DateTime.UtcNow);
        }
        catch (Exception)
        {
            return new MemorySnapshot(0, 0, GC.GetTotalMemory(false) / 1048576.0, DateTime.UtcNow);
        }
    }

    /// <summary>Дельта фазы (может быть отрицательной при освобождении/деградации оффлоада).</summary>
    public static (double WorkingSetMb, double PrivateMb, double GcHeapMb) Delta(MemorySnapshot before, MemorySnapshot after) =>
        (after.WorkingSetMb - before.WorkingSetMb, after.PrivateMb - before.PrivateMb, after.GcHeapMb - before.GcHeapMb);

    /// <summary>
    /// Логирует NATIVE-ALLOC-PHASE по двум фазам загрузки и публикует факт в телеметрию,
    /// чтобы RESOURCE-HEARTBEAT/MEMORY-ATTRIBUTION сверяли ожидание с измерением.
    /// </summary>
    public static void ReportLoadPhases(MemorySnapshot before, MemorySnapshot afterWeights, MemorySnapshot afterContext,
        int ctx, int gpuLayers, string kvType)
    {
        var w = Delta(before, afterWeights);
        var c = Delta(afterWeights, afterContext);

        TradeLog.Info("NATIVE-ALLOC-PHASE", null,
            $"phase=weights ws_delta_mb={N(w.WorkingSetMb)} private_delta_mb={N(w.PrivateMb)} gc_delta_mb={N(w.GcHeapMb)} " +
            $"ws_after_mb={N(afterWeights.WorkingSetMb)} ctx={ctx} gpu_layers={gpuLayers} kv={kvType} " +
            "— фаза загрузки весов (mmap/VRAM-копии), нативная память вне GC-кучи");

        TradeLog.Info("NATIVE-ALLOC-PHASE", null,
            $"phase=context ws_delta_mb={N(c.WorkingSetMb)} private_delta_mb={N(c.PrivateMb)} gc_delta_mb={N(c.GcHeapMb)} " +
            $"ws_after_mb={N(afterContext.WorkingSetMb)} ctx={ctx} gpu_layers={gpuLayers} kv={kvType} " +
            "— фаза создания контекста: KV-кэш + compute-буферы (аллоцируются ДО первого инференса)");

        AiInferenceTelemetry.SetMeasuredLoadPhases(w.WorkingSetMb, w.PrivateMb, c.WorkingSetMb, c.PrivateMb, ctx, gpuLayers, kvType);
    }

    private static string N(double v) => v.ToString("F1", CultureInfo.InvariantCulture);
}
