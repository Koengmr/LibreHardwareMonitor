// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using LibreHardwareMonitor.Interop;

namespace LibreHardwareMonitor.Hardware.Gpu;

internal sealed class NvidiaMlGpu : GenericGpu
{
    private readonly int _nvmlIndex;
    private readonly string _pciBusId;
    private readonly string _deviceId;

    private readonly Sensor _coreTemperature;
    private readonly Sensor _memoryTemperature;
    private readonly Sensor _coreClock;
    private readonly Sensor _memoryClock;
    private readonly Sensor _smClock;
    private readonly Sensor _coreLoad;
    private readonly Sensor _memoryControllerLoad;
    private readonly Sensor _memoryLoad;
    private readonly Sensor _memoryFree;
    private readonly Sensor _memoryUsed;
    private readonly Sensor _memoryTotal;
    private readonly Sensor _powerUsage;
    private readonly Sensor _pcieThroughputRx;
    private readonly Sensor _pcieThroughputTx;
    private readonly Sensor _fanControl;

    public NvidiaMlGpu(int adapterIndex, int nvmlIndex, string name, NvidiaML.NvmlPciInfo? pciInfo, ISettings settings)
        : base(FormatName(name),
               new Identifier("gpu-nvidia", adapterIndex.ToString(CultureInfo.InvariantCulture)),
               settings)
    {
        _nvmlIndex = nvmlIndex;
        _pciBusId = pciInfo?.busId;
        _deviceId = pciInfo is { } pci
            ? $"PCI\\VEN_{pci.pciVendorId:X4}&DEV_{pci.pciDeviceId:X4}&SUBSYS_{pci.pciSubSystemId:X8}"
            : _pciBusId;

        _coreTemperature = new Sensor("GPU Core", 0, SensorType.Temperature, this, settings);
        _memoryTemperature = new Sensor("GPU Memory", 1, SensorType.Temperature, this, settings);

        _coreClock = new Sensor("GPU Core", 0, SensorType.Clock, this, settings);
        _memoryClock = new Sensor("GPU Memory", 1, SensorType.Clock, this, settings);
        _smClock = new Sensor("GPU SM", 2, SensorType.Clock, this, settings);

        _coreLoad = new Sensor("GPU Core", 0, SensorType.Load, this, settings);
        _memoryControllerLoad = new Sensor("GPU Memory Controller", 1, SensorType.Load, this, settings);
        _memoryLoad = new Sensor("GPU Memory", 2, SensorType.Load, this, settings);

        _memoryFree = new Sensor("GPU Memory Free", 0, SensorType.Data, this, settings);
        _memoryUsed = new Sensor("GPU Memory Used", 1, SensorType.Data, this, settings);
        _memoryTotal = new Sensor("GPU Memory Total", 2, SensorType.Data, this, settings);

        _powerUsage = new Sensor("GPU Package", 0, SensorType.Power, this, settings);

        _pcieThroughputRx = new Sensor("GPU PCIe Rx", 0, SensorType.Throughput, this, settings);
        _pcieThroughputTx = new Sensor("GPU PCIe Tx", 1, SensorType.Throughput, this, settings);

        _fanControl = new Sensor("GPU Fan", 0, SensorType.Control, this, settings);

        Update();
    }

    public override string DeviceId => _deviceId;

    public override HardwareType HardwareType => HardwareType.GpuNvidia;

    private static string FormatName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "NVIDIA GPU (NVML)";

        name = name.Trim();
        return name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase) ? name : "NVIDIA " + name;
    }

    private NvidiaML.NvmlDevice? GetNvmlDevice()
    {
        if (!NvidiaML.IsAvailable && !NvidiaML.Initialize())
            return null;

        if (!string.IsNullOrEmpty(_pciBusId))
        {
            NvidiaML.NvmlDevice? byBus = NvidiaML.NvmlDeviceGetHandleByPciBusId(_pciBusId);
            if (byBus.HasValue)
                return byBus;
        }

        return NvidiaML.NvmlDeviceGetHandleByIndex(_nvmlIndex);
    }

    public override void Update()
    {
        try
        {
            uint? coreTemp = null;
            uint? memTemp = null;
            uint? coreClock = null;
            uint? memClock = null;
            uint? smClock = null;
            NvidiaML.NvmlUtilization? util = null;
            NvidiaML.NvmlMemory? mem = null;
            int? powerUsage = null;
            uint? rx = null;
            uint? tx = null;
            uint? fanSpeed = null;

            lock (NvidiaML.SyncRoot)
            {
                NvidiaML.NvmlDevice? device = GetNvmlDevice();
                if (device.HasValue)
                {
                    NvidiaML.NvmlDevice dev = device.Value;
                    coreTemp = NvidiaML.NvmlDeviceGetTemperature(dev, NvidiaML.NvmlTemperatureSensor.Gpu);
                    memTemp = NvidiaML.NvmlDeviceGetMemoryTemperature(dev);
                    coreClock = NvidiaML.NvmlDeviceGetClockInfo(dev, NvidiaML.NvmlClockType.Graphics);
                    memClock = NvidiaML.NvmlDeviceGetClockInfo(dev, NvidiaML.NvmlClockType.Mem);
                    smClock = NvidiaML.NvmlDeviceGetClockInfo(dev, NvidiaML.NvmlClockType.Sm);
                    util = NvidiaML.NvmlDeviceGetUtilizationRates(dev);
                    mem = NvidiaML.NvmlDeviceGetMemoryInfo(dev);
                    powerUsage = NvidiaML.NvmlDeviceGetPowerUsage(dev);
                    rx = NvidiaML.NvmlDeviceGetPcieThroughput(dev, NvidiaML.NvmlPcieUtilCounter.RxBytes);
                    tx = NvidiaML.NvmlDeviceGetPcieThroughput(dev, NvidiaML.NvmlPcieUtilCounter.TxBytes);
                    fanSpeed = NvidiaML.NvmlDeviceGetFanSpeed(dev);
                }
            }

            if (coreTemp.HasValue)
            {
                _coreTemperature.Value = coreTemp.Value;
                ActivateSensor(_coreTemperature);
            }

            if (memTemp.HasValue)
            {
                _memoryTemperature.Value = memTemp.Value;
                ActivateSensor(_memoryTemperature);
            }

            if (coreClock.HasValue)
            {
                _coreClock.Value = coreClock.Value;
                ActivateSensor(_coreClock);
            }

            if (memClock.HasValue)
            {
                _memoryClock.Value = memClock.Value;
                ActivateSensor(_memoryClock);
            }

            if (smClock.HasValue)
            {
                _smClock.Value = smClock.Value;
                ActivateSensor(_smClock);
            }

            if (util is { } u)
            {
                _coreLoad.Value = u.gpu;
                ActivateSensor(_coreLoad);

                _memoryControllerLoad.Value = u.memory;
                ActivateSensor(_memoryControllerLoad);
            }

            if (mem is { } m && m.total > 0)
            {
                _memoryTotal.Value = m.total;
                ActivateSensor(_memoryTotal);

                _memoryFree.Value = m.free;
                ActivateSensor(_memoryFree);

                _memoryUsed.Value = m.used;
                ActivateSensor(_memoryUsed);

                _memoryLoad.Value = (float)m.used / m.total * 100f;
                ActivateSensor(_memoryLoad);
            }

            if (powerUsage.HasValue)
            {
                _powerUsage.Value = powerUsage.Value / 1000f;
                ActivateSensor(_powerUsage);
            }

            if (rx.HasValue)
            {
                _pcieThroughputRx.Value = rx.Value * 1024f;
                ActivateSensor(_pcieThroughputRx);
            }

            if (tx.HasValue)
            {
                _pcieThroughputTx.Value = tx.Value * 1024f;
                ActivateSensor(_pcieThroughputTx);
            }

            if (fanSpeed.HasValue)
            {
                _fanControl.Value = fanSpeed.Value;
                ActivateSensor(_fanControl);
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine($"{nameof(NvidiaMlGpu)} {nameof(Update)} failed for '{Name}' ({Identifier}): {e}");
        }
    }

    public override string GetReport()
    {
        StringBuilder r = new();
        r.AppendLine("Nvidia GPU (NVML)");
        r.AppendLine();
        r.Append("Name: ");
        r.AppendLine(_name);
        r.Append("NVML Index: ");
        r.AppendLine(_nvmlIndex.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(_pciBusId))
        {
            r.Append("PCI Bus ID: ");
            r.AppendLine(_pciBusId);
        }
        r.AppendLine();
        return r.ToString();
    }
}
