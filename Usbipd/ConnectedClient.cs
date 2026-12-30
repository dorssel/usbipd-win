// SPDX-FileCopyrightText: 2020 Frans van Dorsselaer
// SPDX-FileCopyrightText: Microsoft Corporation
//
// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Usbipd.Automation;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;

using static Usbipd.Interop.UsbIp;
using static Usbipd.Interop.VBoxUsb;
using static Usbipd.Tools;

namespace Usbipd;

sealed class ConnectedClient(ILogger<ConnectedClient> logger, ClientContext clientContext, IServiceProvider serviceProvider)
{
    readonly ILogger Logger = logger;
    readonly ClientContext ClientContext = clientContext;
    readonly IServiceProvider ServiceProvider = serviceProvider;
    readonly NetworkStream Stream = clientContext.TcpClient.GetStream();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var opCode = await ReceiveOpCodeAsync(cancellationToken);
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.Debug($"Received opcode: {opCode}");
            }
            switch (opCode)
            {
                case OpCode.OP_REQ_DEVLIST:
                    await HandleRequestDeviceListAsync(cancellationToken);
                    break;
                case OpCode.OP_REQ_IMPORT:
                    await HandleRequestImportAsync(cancellationToken);
                    break;
                case OpCode.OP_REP_DEVLIST:
                case OpCode.OP_REP_IMPORT:
                default:
                    throw new ProtocolViolationException($"unexpected opcode {opCode}");
            }
        }
        catch (Exception ex)
        {
            // EndOfStream is client hang ups and OperationCanceled is detachments;
            // neither are an error but part of normal functionality.
            if (ex is not (EndOfStreamException or OperationCanceledException))
            {
                Logger.ClientError(ex);
            }
            throw;
        }
    }

    static IEnumerable<Device> GetDevicesAvailableForClient(IPAddress ipAddress)
    {
        return DeviceExtensions.GetAll().Where(device =>
        {
            if (!device.BusId.HasValue)
            {
                // The device is not currently plugged in.
                return false;
            }
            if (device.BusId.Value.IsIncompatibleHub)
            {
                // The hub the device is plugged into is incompatible.
                return false;
            }
            if (device.PersistedGuid.HasValue)
            {
                // Device is already bound, so available for attach.
                return true;
            }
            return Policy.IsAutoBindAllowed(device, ipAddress);
        });
    }

    async Task HandleRequestDeviceListAsync(CancellationToken cancellationToken)
    {
        var exportedDevices = new List<ExportedDevice>();
        foreach (var device in GetDevicesAvailableForClient(ClientContext.ClientAddress))
        {
            try
            {
                exportedDevices.Add(await ExportedDevice.GetExportedDevice(device, cancellationToken));
            }
            catch (ConfigurationManagerException) { }
            catch (Win32Exception) { }
        }

        await SendOpCodeAsync(OpCode.OP_REP_DEVLIST, Status.ST_OK);

        // reply count
        var buf = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)exportedDevices.Count);
        await Stream.WriteAsync(buf, cancellationToken);

        foreach (var exportedDevice in exportedDevices)
        {
            exportedDevice.Serialize(Stream, true);
        }
    }

    async Task HandleRequestImportAsync(CancellationToken cancellationToken)
    {
        BusId busId;
        {
            var buf = new byte[SYSFS_BUS_ID_SIZE];
            await Stream.ReadMessageAsync(buf, cancellationToken);
            if (!BusId.TryParse(Encoding.UTF8.GetString([.. buf.TakeWhile(b => b != 0)]), out busId))
            {
                await SendOpCodeAsync(OpCode.OP_REP_IMPORT, Status.ST_NODEV);
                return;
            }
        }

        // whatever happens, try to report "something" to the client
        var status = Status.ST_ERROR;

        VBoxUsbMon? mon = null;
        try
        {
            {
                // Auto-bind if necessary *and* allowed.
                var bindDevice = GetDevicesAvailableForClient(ClientContext.ClientAddress).SingleOrDefault(d => d.BusId.HasValue && d.BusId.Value == busId);
                if (bindDevice is null)
                {
                    await SendOpCodeAsync(OpCode.OP_REP_IMPORT, Status.ST_NODEV);
                    return;
                }
                if (!bindDevice.PersistedGuid.HasValue)
                {
                    // The device is not currently bound, but it is allowed by the policy. Auto-bind it now...
                    Logger.AutoBind(ClientContext.ClientAddress, busId, bindDevice.InstanceId);
                    UsbipdRegistry.Instance.Persist(bindDevice.InstanceId, bindDevice.Description);
                }
            }

            var device = UsbipdRegistry.Instance.GetBoundDevices().SingleOrDefault(d => d.BusId.HasValue && d.BusId.Value == busId);
            if (device is null)
            {
                await SendOpCodeAsync(OpCode.OP_REP_IMPORT, Status.ST_NODEV);
                return;
            }
            Debug.Assert(device.BusId.HasValue);
            Debug.Assert(device.PersistedGuid.HasValue);

            if (device.ClientIPAddress is not null)
            {
                await SendOpCodeAsync(OpCode.OP_REP_IMPORT, Status.ST_DEV_BUSY);
                return;
            }

            var exportedDevice = await ExportedDevice.GetExportedDevice(device, cancellationToken);

            status = Status.ST_NA;

            ulong filterId = 0;
            try
            {
                if (!WindowsDevice.TryCreate(device.InstanceId, out var windowsDevice))
                {
                    await SendOpCodeAsync(OpCode.OP_REP_IMPORT, Status.ST_NODEV);
                    return;
                }
                // We use the modern way to restart the device, which works much better than the obsolete VBoxUsbMon port cycling.
                using var restartingDevice = new RestartingDevice(windowsDevice);
                if (!windowsDevice.HasVBoxDriver)
                {
                    mon = new VBoxUsbMon();
                    var version = await mon.GetVersion();
                    if (!VBoxUsbMon.IsVersionSupported(version))
                    {
                        throw new NotSupportedException($"VBoxUsbMon version {version.major}.{version.minor} is not supported.");
                    }
                    filterId = await mon.AddFilter(exportedDevice);
                }
            }
            catch (ConfigurationManagerException ex) when (ex.ConfigRet == CONFIGRET.CR_REMOVE_VETOED)
            {
                // The host is actively using the device.
                status = Status.ST_DEV_BUSY;
                throw;
            }

            status = Status.ST_DEV_ERR;
            var sw = new Stopwatch();
            sw.Start();
            (var vboxDevice, ClientContext.AttachedDevice) = await VBoxUsb.ClaimDevice(device.BusId.Value);
            sw.Stop();
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.Debug($"Claiming took {sw.ElapsedMilliseconds} ms");
            }
            ClientContext.AttachedBusId = device.BusId;

            CM_Unregister_NotificationSafeHandle? notification = null;
            Logger.ClientAttach(ClientContext.ClientAddress, busId, device.InstanceId);
            try
            {
                status = Status.ST_OK;
                await SendOpCodeAsync(OpCode.OP_REP_IMPORT, Status.ST_OK);
                exportedDevice.Serialize(Stream, false);

                // setup token to free device
                using var attachedClientTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var cancelEvent = new AutoResetEvent(false);
                _ = ThreadPool.RegisterWaitForSingleObject(cancelEvent, (state, timedOut) =>
                {
                    Logger.Debug("Unbind or unplug while attached");
                    try
                    {
                        attachedClientTokenSource.Cancel();
                    }
                    catch (ObjectDisposedException) { }
                }, null, Timeout.Infinite, true);

                // Detect unplug.
                unsafe // DevSkim: ignore DS172412
                {
                    CM_NOTIFY_FILTER filter = new()
                    {
                        cbSize = (uint)Unsafe.SizeOf<CM_NOTIFY_FILTER>(),
                        FilterType = CM_NOTIFY_FILTER_TYPE.CM_NOTIFY_FILTER_TYPE_DEVICEHANDLE,
                        u = {
                            DeviceHandle =
                            {
                                hTarget = ClientContext.AttachedDevice.DangerousGetHandle(),
                            },
                        },
                    };

                    [UnmanagedCallersOnly(CallConvs = new Type[] { typeof(CallConvStdcall) })]
                    static uint callback(HCMNOTIFICATION notify, void* context, CM_NOTIFY_ACTION action, CM_NOTIFY_EVENT_DATA* eventData, uint eventDataSize)
                    {
                        if (action is CM_NOTIFY_ACTION.CM_NOTIFY_ACTION_DEVICEREMOVEPENDING or CM_NOTIFY_ACTION.CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE)
                        {
                            _ = PInvoke.SetEvent((HANDLE)(nint)context);
                        }
                        return (uint)WIN32_ERROR.ERROR_SUCCESS;
                    }

                    PInvoke.CM_Register_Notification(filter, (void*)cancelEvent.SafeWaitHandle.DangerousGetHandle(), &callback, out notification)
                        .ThrowOnError(nameof(PInvoke.CM_Register_Notification));
                }

                // Detect unbind.
                using var attachedKey = UsbipdRegistry.Instance.SetDeviceAsAttached(device.PersistedGuid.Value, device.BusId.Value, ClientContext.ClientAddress,
                    vboxDevice.InstanceId);
                var result = PInvoke.RegNotifyChangeKeyValue(attachedKey.Handle, false,
                    Windows.Win32.System.Registry.REG_NOTIFY_FILTER.REG_NOTIFY_THREAD_AGNOSTIC, cancelEvent.SafeWaitHandle, true);
                if (result != WIN32_ERROR.ERROR_SUCCESS)
                {
                    throw new Win32Exception((int)result, nameof(PInvoke.RegNotifyChangeKeyValue));
                }

                await ServiceProvider.GetRequiredService<AttachedClient>().RunAsync(attachedClientTokenSource.Token);
            }
            finally
            {
                notification?.Dispose();

                if (exportedDevice.Interfaces.Any(i => i.Item1 == UsbVideoInterfaceClass))
                {
                    await QuiesceVideoDeviceAsync(ClientContext.AttachedDevice, busId, exportedDevice.Interfaces.Count);
                }

                _ = UsbipdRegistry.Instance.SetDeviceAsDetached(device.PersistedGuid.Value);

                ClientContext.AttachedDevice.Dispose();

                Logger.ClientDetach(ClientContext.ClientAddress, busId, device.InstanceId);

                try
                {
                    // We use the modern way to restart the device, which works much better than the obsolete VBoxUsbMon port cycling.
                    using var restartingDevice = new RestartingDevice(vboxDevice);
                    if (mon is not null)
                    {
                        await mon.RemoveFilter(filterId);
                    }
                }
                catch (ConfigurationManagerException) { }
            }
        }
        catch
        {
            if (status != Status.ST_OK)
            {
                try
                {
                    // We'll do our best to report back to the client, but if that
                    // fails we'll throw the *original* exception.
                    await SendOpCodeAsync(OpCode.OP_REP_IMPORT, status);
                }
#pragma warning disable CA1031 // Do not catch general exception types
                catch { }
#pragma warning restore CA1031 // Do not catch general exception types
            }
            throw;
        }
        finally
        {
            mon?.Dispose();
        }
    }

    const byte UsbVideoInterfaceClass = 0x0e;
    static readonly TimeSpan QuiesceStepTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Some UVC cameras keep streaming when they are released mid-stream (client detach, unbind, network loss),
    /// after which they only recover by replugging; SET_CONFIGURATION 0 alone does not stop them.
    /// Closing the VBoxUsb handle does not abort the pipes, so before releasing we do what a clean close followed by
    /// a replug would do: SET_INTERFACE alt 0 on every interface (aborts its pipes first), SET_CONFIGURATION 0,
    /// and finally a port reset so the device firmware starts over.
    /// VBoxUsb waits indefinitely for the device, so a device that no longer responds must not block the release.
    /// </summary>
    async Task QuiesceVideoDeviceAsync(DeviceFile device, BusId busId, int interfaceCount)
    {
        for (var i = 0; i < interfaceCount; ++i)
        {
            var selectInterface = new UsbSupSelectInterface() { bInterfaceNumber = (byte)i, bAlternateSetting = 0 };
            if (!await TryQuiesceStepAsync(busId, $"SET_INTERFACE {i} alt 0",
                () => device.IoControlAsync(SUPUSB_IOCTL.USB_SELECT_INTERFACE, StructToBytes(selectInterface), null)))
            {
                return;
            }
        }
        if (!await TryQuiesceStepAsync(busId, "SET_CONFIGURATION 0",
            () => device.IoControlAsync(SUPUSB_IOCTL.USB_SET_CONFIG, StructToBytes(new UsbSupSetConfig() { bConfigurationValue = 0 }), null)))
        {
            return;
        }
        if (await TryQuiesceStepAsync(busId, "port reset", () => device.IoControlAsync(SUPUSB_IOCTL.USB_RESET, null, null)))
        {
            Logger.VideoDeviceQuiesced(busId);
        }
    }

    /// <returns>false only if the device did not respond in time; later steps would hang as well.</returns>
    async Task<bool> TryQuiesceStepAsync(BusId busId, string step, Func<Task<uint>> startIoctl)
    {
        try
        {
            // IoControlAsync throws synchronously when DeviceIoControl fails immediately.
            _ = await startIoctl().WaitAsync(QuiesceStepTimeout);
        }
        catch (TimeoutException)
        {
            Logger.VideoDeviceQuiesceFailed(busId, step, $"no response within {QuiesceStepTimeout.TotalSeconds} s");
            return false;
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
        {
            Logger.VideoDeviceQuiesceFailed(busId, step, ex.Message);
        }
        return true;
    }

    async Task<OpCode> ReceiveOpCodeAsync(CancellationToken cancellationToken)
    {
        var buf = new byte[8];
        await Stream.ReadMessageAsync(buf, cancellationToken);

        // marshal and validate
        var version = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(0));
        if (version != USBIP_VERSION)
        {
            throw new ProtocolViolationException(
                $"USB/IP protocol version mismatch: expected {USBIP_VERSION.UsbIpVersionToVersion()}, got {version.UsbIpVersionToVersion()}");
        }

        var opCode = (OpCode)BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2));
        if (!Enum.IsDefined(opCode))
        {
            throw new ProtocolViolationException($"illegal opcode: {(ushort)opCode}");
        }

        var status = (Status)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4));
        return Enum.IsDefined(status) ? status == Status.ST_OK ? opCode
            : throw new ProtocolViolationException($"error status at peer: {status}")
            : throw new ProtocolViolationException($"illegal status: {status}");
    }

    async Task SendOpCodeAsync(OpCode opCode, Status status)
    {
        var buf = new byte[8];

        // marshal
        BinaryPrimitives.WriteUInt16BigEndian(buf, USBIP_VERSION);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2), (ushort)opCode);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4), (uint)status);

        await Stream.WriteAsync(buf);
    }
}
