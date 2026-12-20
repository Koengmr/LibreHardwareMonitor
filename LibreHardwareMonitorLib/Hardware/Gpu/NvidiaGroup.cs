// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Interop;

namespace LibreHardwareMonitor.Hardware.Gpu;

internal class NvidiaGroup : IGroup, IHardwareChanged
{
    private readonly Dictionary<NvApi.NvPhysicalGpuHandle, NvidiaGpu> _hardwareByHandle = new();
    private readonly Dictionary<string, NvidiaMlGpu> _nvmlHardwareByBusId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Hardware> _hardware = [];
    private readonly StringBuilder _report = new();
    private readonly ISettings _settings;

    private CancellationTokenSource _cancellationTokenSource;
    private bool _disposed;
    private Task _monitorTask;
    private bool _nvidiaWasAvailable;
    private bool _nvmlReportLogged;

    public NvidiaGroup(ISettings settings)
    {
        _settings = settings;

        _report.AppendLine("NvApi");
        _report.AppendLine();

        if (Software.OperatingSystem.IsUnix)
        {
            _report.AppendLine("Status: Not supported on Unix for NvApi group");
            _report.AppendLine();
            return;
        }

        RefreshHardware(raiseEvents: false);
        StartMonitorTask();
    }

    public event HardwareEventHandler HardwareAdded;

    public event HardwareEventHandler HardwareRemoved;

    public IReadOnlyList<IHardware> Hardware
    {
        get { return _hardware; }
    }

    public string GetReport() => _report.ToString();

    public void Close()
    {
        _disposed = true;

        _cancellationTokenSource?.Cancel();

        try
        {
            _monitorTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // ignored
        }

        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;
        _monitorTask = null;

        var hardwareToClose = _hardware.ToList();

        _hardware.Clear();
        _hardwareByHandle.Clear();
        _nvmlHardwareByBusId.Clear();

        foreach (Hardware gpu in hardwareToClose)
            gpu.Close();

        NvidiaML.Close();
    }

    private void StartMonitorTask()
    {
        CancellationTokenSource cts = new();
        _cancellationTokenSource = cts;

        CancellationToken token = cts.Token;

        _monitorTask = Task.Run(async () =>
                                {
                                    while (!token.IsCancellationRequested)
                                    {
                                        try
                                        {
                                            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                                        }
                                        catch (TaskCanceledException)
                                        {
                                            break;
                                        }

                                        if (_disposed)
                                        {
                                            break;
                                        }

                                        RefreshHardware(raiseEvents: true);
                                    }
                                },
                                token);
    }

    private void RefreshHardware(bool raiseEvents)
    {
        if (_disposed)
        {
            return;
        }

        bool nvApiAvailable = TryEnumerateGpus(out NvApi.NvPhysicalGpuHandle[] handles, out int count);
        List<Hardware> removed = [];

        if (!nvApiAvailable)
        {
            if (_hardwareByHandle.Count > 0)
            {
                foreach (NvidiaGpu gpu in _hardwareByHandle.Values)
                {
                    _hardware.Remove(gpu);
                    removed.Add(gpu);
                }

                _hardwareByHandle.Clear();
            }

            _nvidiaWasAvailable = false;
        }
        else
        {
            // Driver was unavailable and came back: force NVML re-init
            if (!_nvidiaWasAvailable)
            {
                if (_nvmlHardwareByBusId.Count == 0)
                    NvidiaML.Close();

                if (NvApi.NvAPI_GetInterfaceVersionString(out string version) == NvApi.NvStatus.OK)
                {
                    _report.Append("Version: ");
                    _report.AppendLine(version);
                }

                _report.Append("Number of GPUs: ");
                _report.AppendLine(count.ToString(CultureInfo.InvariantCulture));
                _report.AppendLine();
            }

            _nvidiaWasAvailable = true;

            IDictionary<NvApi.NvPhysicalGpuHandle, NvApi.NvDisplayHandle> displayHandles = GetDisplayHandles();
            HashSet<NvApi.NvPhysicalGpuHandle> currentSet = [.. handles.Take(count)];

            foreach (KeyValuePair<NvApi.NvPhysicalGpuHandle, NvidiaGpu> pair in _hardwareByHandle.ToList())
            {
                if (!currentSet.Contains(pair.Key))
                {
                    _hardwareByHandle.Remove(pair.Key);
                    _hardware.Remove(pair.Value);
                    removed.Add(pair.Value);
                }
            }

            for (int i = 0; i < count; ++i)
            {
                NvApi.NvPhysicalGpuHandle handle = handles[i];

                if (_hardwareByHandle.ContainsKey(handle))
                    continue;

                displayHandles.TryGetValue(handle, out NvApi.NvDisplayHandle displayHandle);

                NvidiaGpu gpu = new(i, handle, displayHandle, _settings);
                _hardwareByHandle.Add(handle, gpu);
                _hardware.Add(gpu);

                if (raiseEvents)
                    HardwareAdded?.Invoke(gpu);
            }
        }

        // Also discover NVML-only GPUs (such as Tesla / compute cards running in TCC mode)
        // that NvAPI_EnumPhysicalGPUs does not report.
        RefreshNvmlOnlyGpus(raiseEvents, removed);

        if (!nvApiAvailable && _nvmlHardwareByBusId.Count == 0)
        {
            NvidiaML.Close();
        }

        foreach (Hardware gpu in removed)
        {
            if (raiseEvents)
                HardwareRemoved?.Invoke(gpu);

            gpu.Close();
        }
    }

    private void RefreshNvmlOnlyGpus(bool raiseEvents, List<Hardware> removed)
    {
        HashSet<uint> nvApiBuses = [];
        foreach (NvidiaGpu gpu in _hardwareByHandle.Values)
        {
            if (gpu.BusId.HasValue)
                nvApiBuses.Add(gpu.BusId.Value);
        }

        List<(int Index, string Key, string Name, NvidiaML.NvmlPciInfo? PciInfo)> discovered = [];

        lock (NvidiaML.SyncRoot)
        {
            if (NvidiaML.IsAvailable || NvidiaML.Initialize())
            {
                uint? nvmlCount = NvidiaML.NvmlDeviceGetCount();
                if (nvmlCount is > 0)
                {
                    for (int i = 0; i < (int)nvmlCount.Value; i++)
                    {
                        NvidiaML.NvmlDevice? dev = NvidiaML.NvmlDeviceGetHandleByIndex(i);
                        if (!dev.HasValue)
                            continue;

                        NvidiaML.NvmlPciInfo? pciInfo = NvidiaML.NvmlDeviceGetPciInfo(dev.Value);
                        if (pciInfo is { } pci && nvApiBuses.Contains(pci.bus))
                            continue;

                        string key = !string.IsNullOrEmpty(pciInfo?.busId)
                            ? pciInfo.Value.busId
                            : $"nvml-{i.ToString(CultureInfo.InvariantCulture)}";

                        string name = NvidiaML.NvmlDeviceGetName(dev.Value);
                        discovered.Add((i, key, name, pciInfo));
                    }
                }
            }
        }

        if (discovered.Count > 0 && !_nvmlReportLogged)
        {
            _nvmlReportLogged = true;
            _report.Append("NVML-only GPUs (e.g. TCC): ");
            _report.AppendLine(discovered.Count.ToString(CultureInfo.InvariantCulture));
            _report.AppendLine();
        }

        HashSet<string> currentKeys = [.. discovered.Select(d => d.Key)];

        foreach (KeyValuePair<string, NvidiaMlGpu> pair in _nvmlHardwareByBusId.ToList())
        {
            if (!currentKeys.Contains(pair.Key))
            {
                _nvmlHardwareByBusId.Remove(pair.Key);
                _hardware.Remove(pair.Value);
                removed.Add(pair.Value);
            }
        }

        int nextAdapterIndex = _hardwareByHandle.Count;
        foreach ((int index, string key, string name, NvidiaML.NvmlPciInfo? pciInfo) in discovered)
        {
            if (_nvmlHardwareByBusId.ContainsKey(key))
                continue;

            int adapterIndex = nextAdapterIndex++;
            while (_hardware.Any(h => h.Identifier.ToString().Equals($"/gpu-nvidia/{adapterIndex.ToString(CultureInfo.InvariantCulture)}", StringComparison.OrdinalIgnoreCase)))
                adapterIndex++;

            NvidiaMlGpu gpu = new(adapterIndex, index, name, pciInfo, _settings);
            _nvmlHardwareByBusId.Add(key, gpu);
            _hardware.Add(gpu);

            if (raiseEvents)
                HardwareAdded?.Invoke(gpu);
        }
    }

    private static IDictionary<NvApi.NvPhysicalGpuHandle, NvApi.NvDisplayHandle> GetDisplayHandles()
    {
        Dictionary<NvApi.NvPhysicalGpuHandle, NvApi.NvDisplayHandle> displayHandles = [];

        if (NvApi.NvAPI_EnumNvidiaDisplayHandle == null || NvApi.NvAPI_GetPhysicalGPUsFromDisplay == null)
        {
            return displayHandles;
        }

        NvApi.NvStatus status = NvApi.NvStatus.OK;
        int i = 0;

        while (status == NvApi.NvStatus.OK)
        {
            NvApi.NvDisplayHandle displayHandle = new();
            status = NvApi.NvAPI_EnumNvidiaDisplayHandle(i, ref displayHandle);
            i++;

            if (status != NvApi.NvStatus.OK)
            {
                continue;
            }

            NvApi.NvPhysicalGpuHandle[] handlesFromDisplay = new NvApi.NvPhysicalGpuHandle[NvApi.MAX_PHYSICAL_GPUS];
            if (NvApi.NvAPI_GetPhysicalGPUsFromDisplay(displayHandle, handlesFromDisplay, out uint countFromDisplay) != NvApi.NvStatus.OK)
            {
                continue;
            }

            for (int j = 0; j < countFromDisplay; j++)
            {
                if (!displayHandles.ContainsKey(handlesFromDisplay[j]))
                {
                    displayHandles.Add(handlesFromDisplay[j], displayHandle);
                }
            }
        }

        return displayHandles;
    }

    private static bool TryEnumerateGpus(out NvApi.NvPhysicalGpuHandle[] handles, out int count)
    {
        handles = new NvApi.NvPhysicalGpuHandle[NvApi.MAX_PHYSICAL_GPUS];
        count = 0;

        NvApi.Initialize();

        if (!NvApi.IsAvailable || NvApi.NvAPI_EnumPhysicalGPUs == null)
        {
            return false;
        }

        NvApi.NvStatus status = NvApi.NvAPI_EnumPhysicalGPUs(handles, out count);
        return status == NvApi.NvStatus.OK && count > 0;
    }
}
