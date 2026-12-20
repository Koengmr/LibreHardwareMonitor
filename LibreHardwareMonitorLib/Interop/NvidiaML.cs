// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;

namespace LibreHardwareMonitor.Interop;

internal static class NvidiaML
{
    private const string LinuxDllName = "nvidia-ml";
    private const string WindowsDllName = "nvml.dll";

    private static readonly object _syncRoot = new();

    private static FreeLibrarySafeHandle _windowsDll;

    private static WindowsNvmlGetCountDelegate _windowsNvmlDeviceGetCount;
    private static WindowsNvmlGetHandleDelegate _windowsNvmlDeviceGetHandleByIndex;
    private static WindowsNvmlGetHandleByPciBusIdDelegate _windowsNvmlDeviceGetHandleByPciBusId;
    private static WindowsNvmlDeviceGetNameDelegate _windowsNvmlDeviceGetName;
    private static WindowsNvmlDeviceGetTemperatureDelegate _windowsNvmlDeviceGetTemperature;
    private static WindowsNvmlDeviceGetFieldValuesDelegate _windowsNvmlDeviceGetFieldValues;
    private static WindowsNvmlDeviceGetClockInfoDelegate _windowsNvmlDeviceGetClockInfo;
    private static WindowsNvmlDeviceGetUtilizationRatesDelegate _windowsNvmlDeviceGetUtilizationRates;
    private static WindowsNvmlDeviceGetMemoryInfoDelegate _windowsNvmlDeviceGetMemoryInfo;
    private static WindowsNvmlDeviceGetFanSpeedDelegate _windowsNvmlDeviceGetFanSpeed;
    private static WindowsNvmlDeviceGetPcieThroughputDelegate _windowsNvmlDeviceGetPcieThroughputDelegate;
    private static WindowsNvmlDeviceGetPciInfo _windowsNvmlDeviceGetPciInfo;
    private static WindowsNvmlGetPowerUsageDelegate _windowsNvmlDeviceGetPowerUsage;
    private static WindowsNvmlDelegate _windowsNvmlInit;
    private static WindowsNvmlDelegate _windowsNvmlShutdown;

    public const uint NvmlFieldIdMemoryTemperature = 82;

    public enum NvmlClockType
    {
        Graphics = 0,
        Sm = 1,
        Mem = 2,
        Video = 3
    }

    public enum NvmlTemperatureSensor
    {
        Gpu = 0
    }

    public enum NvmlPcieUtilCounter
    {
        TxBytes = 0,
        RxBytes = 1
    }

    public enum NvmlReturn
    {
        /// <summary>
        /// The operation was successful
        /// </summary>
        Success = 0,

        /// <summary>
        /// NvidiaML was not first initialized with nvmlInit()
        /// </summary>
        Uninitialized = 1,

        /// <summary>
        /// A supplied argument is invalid
        /// </summary>
        InvalidArgument = 2,

        /// <summary>
        /// The requested operation is not available on target device
        /// </summary>
        NotSupported = 3,

        /// <summary>
        /// The current user does not have permission for operation
        /// </summary>
        NoPermission = 4,

        /// <summary>
        /// A query to find an object was unsuccessful
        /// </summary>
        NotFound = 6,

        /// <summary>
        /// An input argument is not large enough
        /// </summary>
        InsufficientSize = 7,

        /// <summary>
        /// A device's external power cables are not properly attached
        /// </summary>
        InsufficientPower = 8,

        /// <summary>
        /// NVIDIA driver is not loaded
        /// </summary>
        DriverNotLoaded = 9,

        /// <summary>
        /// User provided timeout passed
        /// </summary>
        TimeOut = 10,

        /// <summary>
        /// NVIDIA Kernel detected an interrupt issue with a GPU
        /// </summary>
        IRQIssue = 11,

        /// <summary>
        /// NvidiaML Shared Library couldn't be found or loaded
        /// </summary>
        LibraryNotFound = 12,

        /// <summary>
        /// Local version of NvidiaML doesn't implement this function
        /// </summary>
        FunctionNotFound = 13,

        /// <summary>
        /// infoROM is corrupted
        /// </summary>
        CorruptedInfoRom = 14,

        /// <summary>
        /// The GPU has fallen off the bus or has otherwise become inaccessible
        /// </summary>
        GpuIsLost = 15,

        /// <summary>
        /// The GPU requires a reset before it can be used again
        /// </summary>
        ResetRequired = 16,

        /// <summary>
        /// The GPU control device has been blocked by the operating system/cgroups
        /// </summary>
        OperatingSystem = 17,

        /// <summary>
        /// RM detects a driver/library version mismatch
        /// </summary>
        LibRmVersionMismatch = 18,

        /// <summary>
        /// An operation cannot be performed because the GPU is currently in use
        /// </summary>
        InUse = 19,

        /// <summary>
        /// An public driver error occurred
        /// </summary>
        Unknown = 999
    }

    public static bool IsAvailable { get; private set; }

    public static object SyncRoot => _syncRoot;

    public static bool Initialize()
    {
        lock (_syncRoot)
        {
            if (IsAvailable)
            {
                return true;
            }

            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    IsAvailable = nvmlInit() == NvmlReturn.Success;
                }
                catch (DllNotFoundException)
                { }
                catch (EntryPointNotFoundException)
                {
                    try
                    {
                        IsAvailable = nvmlInitLegacy() == NvmlReturn.Success;
                    }
                    catch (EntryPointNotFoundException)
                    { }
                }
            }
            else if (IsNvmlCompatibleWindowsVersion())
            {
                // Attempt to load the Nvidia Management Library from the
                // windows standard search order for applications. This will
                // help installations that either have the library in
                // %windir%/system32 or provide their own library
                _windowsDll = PInvoke.LoadLibrary(WindowsDllName);

                // If there is no dll in the path, then attempt to load it
                // from program files
                if (_windowsDll.IsInvalid)
                {
                    string programFilesDirectory = Environment.ExpandEnvironmentVariables("%ProgramW6432%");
                    string dllPath = Path.Combine(programFilesDirectory, @"NVIDIA Corporation\NVSMI", WindowsDllName);

                    _windowsDll = PInvoke.LoadLibrary(dllPath);
                }

                IsAvailable = !_windowsDll.IsInvalid && InitialiseDelegates() && (_windowsNvmlInit() == NvmlReturn.Success);

                if (!IsAvailable)
                    _windowsDll.Dispose();
            }

            return IsAvailable;
        }
    }

    private static bool IsNvmlCompatibleWindowsVersion()
    {
        return Software.OperatingSystem.Is64Bit && ((Environment.OSVersion.Version.Major > 6) || (Environment.OSVersion.Version.Major == 6 && Environment.OSVersion.Version.Minor >= 1));
    }

    private static bool InitialiseDelegates()
    {
        IntPtr nvmlInit = PInvoke.GetProcAddress(_windowsDll, "nvmlInit_v2");

        if (nvmlInit != IntPtr.Zero)
        {
            _windowsNvmlInit = Marshal.GetDelegateForFunctionPointer<WindowsNvmlDelegate>(nvmlInit);
        }
        else
        {
            nvmlInit = PInvoke.GetProcAddress(_windowsDll, "nvmlInit");
            if (nvmlInit != IntPtr.Zero)
                _windowsNvmlInit = Marshal.GetDelegateForFunctionPointer<WindowsNvmlDelegate>(nvmlInit);
            else
                return false;
        }

        IntPtr nvmlShutdown = PInvoke.GetProcAddress(_windowsDll, "nvmlShutdown");
        if (nvmlShutdown != IntPtr.Zero)
            _windowsNvmlShutdown = Marshal.GetDelegateForFunctionPointer<WindowsNvmlDelegate>(nvmlShutdown);
        else
            return false;

        IntPtr nvmlGetHandle = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetHandleByIndex_v2");
        if (nvmlGetHandle != IntPtr.Zero)
            _windowsNvmlDeviceGetHandleByIndex = Marshal.GetDelegateForFunctionPointer<WindowsNvmlGetHandleDelegate>(nvmlGetHandle);
        else
        {
            nvmlGetHandle = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetHandleByIndex");
            if (nvmlGetHandle != IntPtr.Zero)
                _windowsNvmlDeviceGetHandleByIndex = Marshal.GetDelegateForFunctionPointer<WindowsNvmlGetHandleDelegate>(nvmlGetHandle);
            else
                return false;
        }

        IntPtr nvmlGetPowerUsage = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetPowerUsage");
        if (nvmlGetPowerUsage != IntPtr.Zero)
            _windowsNvmlDeviceGetPowerUsage = Marshal.GetDelegateForFunctionPointer<WindowsNvmlGetPowerUsageDelegate>(nvmlGetPowerUsage);
        else
            return false;

        IntPtr nvmlGetPcieThroughput = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetPcieThroughput");
        if (nvmlGetPcieThroughput != IntPtr.Zero)
            _windowsNvmlDeviceGetPcieThroughputDelegate = Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetPcieThroughputDelegate>(nvmlGetPcieThroughput);
        else
            return false;

        IntPtr nvmlGetHandlePciBus = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetHandleByPciBusId_v2");
        if (nvmlGetHandlePciBus != IntPtr.Zero)
            _windowsNvmlDeviceGetHandleByPciBusId = Marshal.GetDelegateForFunctionPointer<WindowsNvmlGetHandleByPciBusIdDelegate>(nvmlGetHandlePciBus);
        else
            return false;

        IntPtr nvmlDeviceGetPciInfo = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetPciInfo_v2");
        if (nvmlDeviceGetPciInfo != IntPtr.Zero)
            _windowsNvmlDeviceGetPciInfo = Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetPciInfo>(nvmlDeviceGetPciInfo);
        else
            return false;

        // Optional delegates used for NVML-only GPUs (e.g. TCC compute cards)
        IntPtr nvmlGetCount = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetCount_v2");
        if (nvmlGetCount == IntPtr.Zero)
            nvmlGetCount = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetCount");
        _windowsNvmlDeviceGetCount = nvmlGetCount != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlGetCountDelegate>(nvmlGetCount) : null;

        IntPtr nvmlGetName = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetName");
        _windowsNvmlDeviceGetName = nvmlGetName != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetNameDelegate>(nvmlGetName) : null;

        IntPtr nvmlGetTemp = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetTemperature");
        _windowsNvmlDeviceGetTemperature = nvmlGetTemp != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetTemperatureDelegate>(nvmlGetTemp) : null;

        IntPtr nvmlGetFieldValues = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetFieldValues");
        _windowsNvmlDeviceGetFieldValues = nvmlGetFieldValues != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetFieldValuesDelegate>(nvmlGetFieldValues) : null;

        IntPtr nvmlGetClockInfo = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetClockInfo");
        _windowsNvmlDeviceGetClockInfo = nvmlGetClockInfo != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetClockInfoDelegate>(nvmlGetClockInfo) : null;

        IntPtr nvmlGetUtilization = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetUtilizationRates");
        _windowsNvmlDeviceGetUtilizationRates = nvmlGetUtilization != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetUtilizationRatesDelegate>(nvmlGetUtilization) : null;

        IntPtr nvmlGetMemoryInfo = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetMemoryInfo");
        _windowsNvmlDeviceGetMemoryInfo = nvmlGetMemoryInfo != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetMemoryInfoDelegate>(nvmlGetMemoryInfo) : null;

        IntPtr nvmlGetFanSpeed = PInvoke.GetProcAddress(_windowsDll, "nvmlDeviceGetFanSpeed");
        _windowsNvmlDeviceGetFanSpeed = nvmlGetFanSpeed != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<WindowsNvmlDeviceGetFanSpeedDelegate>(nvmlGetFanSpeed) : null;

        return true;
    }

    public static void Close()
    {
        lock (_syncRoot)
        {
            if (IsAvailable)
            {
                if (Software.OperatingSystem.IsUnix)
                {
                    nvmlShutdown();
                }
                else if (!_windowsDll.IsInvalid)
                {
                    _windowsNvmlShutdown();
                    _windowsDll.Dispose();
                }

                IsAvailable = false;
            }
        }
    }

    public static NvmlDevice? NvmlDeviceGetHandleByIndex(int index)
    {
        if (IsAvailable)
        {
            NvmlDevice nvmlDevice;
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetHandleByIndex(index, out nvmlDevice) == NvmlReturn.Success)
                        return nvmlDevice;
                }
                catch (EntryPointNotFoundException)
                {
                    if (nvmlDeviceGetHandleByIndexLegacy(index, out nvmlDevice) == NvmlReturn.Success)
                        return nvmlDevice;
                }
            }
            else
            {
                try
                {
                    if (_windowsNvmlDeviceGetHandleByIndex(index, out nvmlDevice) == NvmlReturn.Success)
                        return nvmlDevice;
                }
                catch { }
            }
        }

        return null;
    }

    public static NvmlDevice? NvmlDeviceGetHandleByPciBusId(string pciBusId)
    {
        if (IsAvailable)
        {
            NvmlDevice nvmlDevice;
            if (Software.OperatingSystem.IsUnix)
            {
                if (nvmlDeviceGetHandleByPciBusId(pciBusId, out nvmlDevice) == NvmlReturn.Success)
                    return nvmlDevice;
            }
            else
            {
                try
                {
                    if (_windowsNvmlDeviceGetHandleByPciBusId(pciBusId, out nvmlDevice) == NvmlReturn.Success)
                        return nvmlDevice;
                }
                catch { }
            }
        }

        return null;
    }

    public static int? NvmlDeviceGetPowerUsage(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            int powerUsage;
            if (Software.OperatingSystem.IsUnix)
            {
                if (nvmlDeviceGetPowerUsage(nvmlDevice, out powerUsage) == NvmlReturn.Success)
                    return powerUsage;
            }
            else
            {
                try
                {
                    if (_windowsNvmlDeviceGetPowerUsage(nvmlDevice, out powerUsage) == NvmlReturn.Success)
                        return powerUsage;
                }
                catch { }
            }
        }

        return null;
    }

    public static uint? NvmlDeviceGetPcieThroughput(NvmlDevice nvmlDevice, NvmlPcieUtilCounter counter)
    {
        if (IsAvailable)
        {
            uint pcieThroughput;
            if (Software.OperatingSystem.IsUnix)
            {
                if (nvmlDeviceGetPcieThroughput(nvmlDevice, counter, out pcieThroughput) == NvmlReturn.Success)
                    return pcieThroughput;
            }
            else
            {
                try
                {
                    if (_windowsNvmlDeviceGetPcieThroughputDelegate(nvmlDevice, counter, out pcieThroughput) == NvmlReturn.Success)
                        return pcieThroughput;
                }
                catch { }
            }
        }

        return null;
    }

    public static NvmlPciInfo? NvmlDeviceGetPciInfo(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            var pci = new NvmlPciInfo();

            if (Software.OperatingSystem.IsUnix)
            {
                if (nvmlDeviceGetPciInfo(nvmlDevice, ref pci) == NvmlReturn.Success)
                    return pci;
            }
            else
            {
                try
                {
                    if (_windowsNvmlDeviceGetPciInfo(nvmlDevice, ref pci) == NvmlReturn.Success)
                        return pci;
                }
                catch { }

            }
        }

        return null;
    }

    public static uint? NvmlDeviceGetCount()
    {
        if (IsAvailable)
        {
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetCount(out uint count) == NvmlReturn.Success)
                        return count;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetCount != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetCount(out uint count) == NvmlReturn.Success)
                        return count;
                }
                catch { }
            }
        }

        return null;
    }

    public static string NvmlDeviceGetName(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            StringBuilder name = new(96);
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetName(nvmlDevice, name, (uint)name.Capacity) == NvmlReturn.Success)
                        return name.ToString();
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetName != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetName(nvmlDevice, name, (uint)name.Capacity) == NvmlReturn.Success)
                        return name.ToString();
                }
                catch { }
            }
        }

        return null;
    }

    public static uint? NvmlDeviceGetTemperature(NvmlDevice nvmlDevice, NvmlTemperatureSensor sensor)
    {
        if (IsAvailable)
        {
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetTemperature(nvmlDevice, sensor, out uint temp) == NvmlReturn.Success)
                        return temp;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetTemperature != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetTemperature(nvmlDevice, sensor, out uint temp) == NvmlReturn.Success)
                        return temp;
                }
                catch { }
            }
        }

        return null;
    }

    public static uint? NvmlDeviceGetMemoryTemperature(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            NvmlFieldValue[] values = new NvmlFieldValue[1];
            values[0].fieldId = NvmlFieldIdMemoryTemperature;

            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetFieldValues(nvmlDevice, 1, values) == NvmlReturn.Success && values[0].nvmlReturn == NvmlReturn.Success)
                        return values[0].uiVal;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetFieldValues != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetFieldValues(nvmlDevice, 1, values) == NvmlReturn.Success && values[0].nvmlReturn == NvmlReturn.Success)
                        return values[0].uiVal;
                }
                catch { }
            }
        }

        return null;
    }

    public static uint? NvmlDeviceGetClockInfo(NvmlDevice nvmlDevice, NvmlClockType clockType)
    {
        if (IsAvailable)
        {
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetClockInfo(nvmlDevice, clockType, out uint clock) == NvmlReturn.Success)
                        return clock;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetClockInfo != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetClockInfo(nvmlDevice, clockType, out uint clock) == NvmlReturn.Success)
                        return clock;
                }
                catch { }
            }
        }

        return null;
    }

    public static NvmlUtilization? NvmlDeviceGetUtilizationRates(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetUtilizationRates(nvmlDevice, out NvmlUtilization util) == NvmlReturn.Success)
                        return util;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetUtilizationRates != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetUtilizationRates(nvmlDevice, out NvmlUtilization util) == NvmlReturn.Success)
                        return util;
                }
                catch { }
            }
        }

        return null;
    }

    public static NvmlMemory? NvmlDeviceGetMemoryInfo(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetMemoryInfo(nvmlDevice, out NvmlMemory mem) == NvmlReturn.Success)
                        return mem;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetMemoryInfo != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetMemoryInfo(nvmlDevice, out NvmlMemory mem) == NvmlReturn.Success)
                        return mem;
                }
                catch { }
            }
        }

        return null;
    }

    public static uint? NvmlDeviceGetFanSpeed(NvmlDevice nvmlDevice)
    {
        if (IsAvailable)
        {
            if (Software.OperatingSystem.IsUnix)
            {
                try
                {
                    if (nvmlDeviceGetFanSpeed(nvmlDevice, out uint speed) == NvmlReturn.Success)
                        return speed;
                }
                catch { }
            }
            else if (_windowsNvmlDeviceGetFanSpeed != null)
            {
                try
                {
                    if (_windowsNvmlDeviceGetFanSpeed(nvmlDevice, out uint speed) == NvmlReturn.Success)
                        return speed;
                }
                catch { }
            }
        }

        return null;
    }

    [DllImport(LinuxDllName, EntryPoint = "nvmlInit_v2", ExactSpelling = true)]
    private static extern NvmlReturn nvmlInit();

    [DllImport(LinuxDllName, EntryPoint = "nvmlInit", ExactSpelling = true)]
    private static extern NvmlReturn nvmlInitLegacy();

    [DllImport(LinuxDllName, EntryPoint = "nvmlShutdown", ExactSpelling = true)]
    private static extern NvmlReturn nvmlShutdown();

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetHandleByIndex_v2", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetHandleByIndex(int index, out NvmlDevice device);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetHandleByPciBusId_v2", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetHandleByPciBusId([MarshalAs(UnmanagedType.LPStr)] string pciBusId, out NvmlDevice device);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetHandleByIndex", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetHandleByIndexLegacy(int index, out NvmlDevice device);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetPowerUsage", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetPowerUsage(NvmlDevice device, out int power);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetPcieThroughput", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetPcieThroughput(NvmlDevice device, NvmlPcieUtilCounter counter, out uint value);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetPciInfo_v2")]
    private static extern NvmlReturn nvmlDeviceGetPciInfo(NvmlDevice device, ref NvmlPciInfo pci);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetCount_v2", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetCount(out uint count);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetName", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern NvmlReturn nvmlDeviceGetName(NvmlDevice device, StringBuilder name, uint length);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetTemperature", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetTemperature(NvmlDevice device, NvmlTemperatureSensor sensor, out uint temp);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetFieldValues", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetFieldValues(NvmlDevice device, int valuesCount, [In, Out] NvmlFieldValue[] values);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetClockInfo", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetClockInfo(NvmlDevice device, NvmlClockType clockType, out uint clock);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetUtilizationRates", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetUtilizationRates(NvmlDevice device, out NvmlUtilization utilization);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetMemoryInfo", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetMemoryInfo(NvmlDevice device, out NvmlMemory memory);

    [DllImport(LinuxDllName, EntryPoint = "nvmlDeviceGetFanSpeed", ExactSpelling = true)]
    private static extern NvmlReturn nvmlDeviceGetFanSpeed(NvmlDevice device, out uint speed);

    private delegate NvmlReturn WindowsNvmlDelegate();

    private delegate NvmlReturn WindowsNvmlGetCountDelegate(out uint count);

    private delegate NvmlReturn WindowsNvmlGetHandleDelegate(int index, out NvmlDevice device);

    private delegate NvmlReturn WindowsNvmlGetHandleByPciBusIdDelegate([MarshalAs(UnmanagedType.LPStr)] string pciBusId, out NvmlDevice device);

    private delegate NvmlReturn WindowsNvmlDeviceGetNameDelegate(NvmlDevice device, [MarshalAs(UnmanagedType.LPStr)] StringBuilder name, uint length);

    private delegate NvmlReturn WindowsNvmlDeviceGetTemperatureDelegate(NvmlDevice device, NvmlTemperatureSensor sensor, out uint temp);

    private delegate NvmlReturn WindowsNvmlDeviceGetFieldValuesDelegate(NvmlDevice device, int valuesCount, [In, Out] NvmlFieldValue[] values);

    private delegate NvmlReturn WindowsNvmlDeviceGetClockInfoDelegate(NvmlDevice device, NvmlClockType clockType, out uint clock);

    private delegate NvmlReturn WindowsNvmlDeviceGetUtilizationRatesDelegate(NvmlDevice device, out NvmlUtilization utilization);

    private delegate NvmlReturn WindowsNvmlDeviceGetMemoryInfoDelegate(NvmlDevice device, out NvmlMemory memory);

    private delegate NvmlReturn WindowsNvmlDeviceGetFanSpeedDelegate(NvmlDevice device, out uint speed);

    private delegate NvmlReturn WindowsNvmlGetPowerUsageDelegate(NvmlDevice device, out int power);

    private delegate NvmlReturn WindowsNvmlDeviceGetPcieThroughputDelegate(NvmlDevice device, NvmlPcieUtilCounter counter, out uint value);

    private delegate NvmlReturn WindowsNvmlDeviceGetPciInfo(NvmlDevice device, ref NvmlPciInfo pci);

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlDevice
    {
        public IntPtr Handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlMemory
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct NvmlFieldValue
    {
        [FieldOffset(0)]
        public uint fieldId;

        [FieldOffset(4)]
        public uint scopeId;

        [FieldOffset(8)]
        public long timestamp;

        [FieldOffset(16)]
        public long latencyUsec;

        [FieldOffset(24)]
        public int valueType;

        [FieldOffset(28)]
        public NvmlReturn nvmlReturn;

        [FieldOffset(32)]
        public uint uiVal;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        public string busId;

        public uint domain;

        public uint bus;

        public uint device;

        public ushort pciVendorId;

        public ushort pciDeviceId;

        public uint pciSubSystemId;

        public uint reserved0;
        public uint reserved1;
        public uint reserved2;
        public uint reserved3;
    }
}
