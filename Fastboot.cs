using LibUsbDotNet;
using LibUsbDotNet.Info;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FastbootCS
{
    /// <summary>
    /// The main Fastboot class.
    /// Contains methods to communicate with fastboot device.
    /// </summary>
    /// <remarks>
    /// Available methods: wait, connect, disconnect, get serial number, execute command, upload data and get devices.
    /// </remarks>
    public class Fastboot
    {
        private const int HEADER_SIZE = 4;
        private const int BLOCK_SIZE = 1024 * 1024;
        public int Timeout { get; set; } = 3000;

        private UsbDevice device;
        private string targetSerialNumber;
        private static string[] targetGuid = ["f72fe0d4-cbcb-407d-8814-9ed673d0dd6b".ToLower(), "1d4b2365-4749-48ea-b38a-7c6fdddd7e26".ToLower()];

        public enum Status
        {
            FAIL,
            OKAY,
            DATA,
            INFO,
            Unknown
        }

        public class Response
        {
            public Status Status { get; set; }
            public string Payload { get; set; }
            public byte[] RawData { get; set; }

            public Response(Status status, string payload)
            {
                Status = status;
                Payload = payload;
            }
        }

        public Fastboot(string serial)
        {
            targetSerialNumber = serial;
        }


        private Status GetStatusFromString(string header)
        {
            switch (header)
            {
                case "INFO":
                    return Status.INFO;
                case "OKAY":
                    return Status.OKAY;
                case "DATA":
                    return Status.DATA;
                case "FAIL":
                    return Status.FAIL;
                default:
                    return Status.Unknown;
            }
        }

        /// <summary>
        /// Connect to target fastboot device.
        /// </summary>
        public void Connect()
        {
            foreach (UsbRegistry usbRegistry in UsbDevice.AllDevices)
            {
                if ((!usbRegistry.DevicePath.Contains(targetGuid[0], StringComparison.OrdinalIgnoreCase))||(!usbRegistry.DevicePath.Contains(targetGuid[1], StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!usbRegistry.Open(out UsbDevice deviceFound) || deviceFound == null)
                    continue;

                try
                {
                    bool isTargetDevice = false;

                    foreach (var config in deviceFound.Configs)
                    {
                        foreach (var iface in config.InterfaceInfoList)
                        {
                            if (((byte)iface.Descriptor.Class == 0xFF && iface.Descriptor.SubClass == 0x42 && iface.Descriptor.Protocol == 0x03 && deviceFound.Info.SerialString == targetSerialNumber)||(((byte)iface.Descriptor.Class == 0xFF && iface.Descriptor.SubClass == 0xFF && iface.Descriptor.Protocol == 0x00 && deviceFound.Info.SerialString == targetSerialNumber)))
                            {
                                device = deviceFound;
                                isTargetDevice = true;
                                break;
                            }
                        }
                        if (isTargetDevice) break;
                    }

                    if (isTargetDevice) break;
                }
                catch
                {
                    // 如果当前设备处理失败，继续尝试下一个设备
                    continue;
                }
            }

            if (device == null)
                throw new Exception($"No devices available with GUID: {targetGuid} and serial: {targetSerialNumber}");

            if (device is IUsbDevice wDev)
            {
                wDev.SetConfiguration(1);
                wDev.ClaimInterface(0);
            }
        }

        /// <summary>
        /// Disconnect from device.
        /// </summary>
        public void Disconnect()
        {
            device.Close();
        }

        /// <summary>
        /// Get device serial number.
        /// </summary>
        /// <returns>Serial number</returns>
        public string GetSerialNumber()
        {
            return device.Info.SerialString;
        }

        /// <summary>
        /// Send command to device and read response.
        /// </summary>
        /// <param name="command">Command as bytes array</param>
        /// <returns>Parsed response from device</returns>
        public Response Command(byte[] command)
        {
            var writeEndpoint = device.OpenEndpointWriter(WriteEndpointID.Ep01);
            var readEndpoint = device.OpenEndpointReader(ReadEndpointID.Ep01);

            writeEndpoint.Write(command, Timeout, out int wrAct);

            if (wrAct != command.Length)
            {
                throw new Exception($"Failed to write command! Transfered: {wrAct} of {command.Length} bytes");
            }

            Status status;
            var response = new StringBuilder();
            var buffer = new byte[1024];
            string strBuffer;

            while (true)
            {
                readEndpoint.Read(buffer, Timeout, out int rdAct);

                strBuffer = Encoding.ASCII.GetString(buffer);

                if (strBuffer.Length < HEADER_SIZE)
                {
                    status = Status.Unknown;
                }
                else
                {
                    var header = new string(strBuffer
                        .Take(HEADER_SIZE)
                        .ToArray());

                    status = GetStatusFromString(header);
                }
                if (status == Status.INFO)
                {
                    response.Append(strBuffer
                    .Skip(HEADER_SIZE + 1)
                    .Take(rdAct - HEADER_SIZE)
                    .ToArray());
                }
                else
                {
                    response.Append(strBuffer
                   .Skip(HEADER_SIZE)
                   .Take(rdAct - HEADER_SIZE)
                   .ToArray());
                }

                response.Append("\n");

                if (status != Status.INFO)
                {
                    break;
                }
            }

            var str = response
                .ToString()
                .Replace("\r", string.Empty)
                .Replace("\0", string.Empty);

            return new Response(status, str)
            {
                RawData = Encoding.ASCII.GetBytes(strBuffer)
            };
        }

        /// <summary>
        /// Send data command to device.
        /// </summary>
        /// <param name="size">Data size (bytes)</param>
        private async Task SendDataCommand(long size)
        {
            if (Command($"download:{size:X8}").Status != Status.DATA)
            {
                throw new Exception($"Invalid response from device! (data size: {size})");
            }
        }

        /// <summary>
        /// Transfer block to device from stream to USB write endpoint with fixed size
        /// </summary>
        /// <param name="stream">Input stream</param>
        /// <param name="writeEndpoint">USB write endpoint</param>
        /// <param name="buffer">Block of data</param>
        /// <param name="size">Data size (bytes)</param>
        private async Task TransferBlock(Stream stream, UsbEndpointWriter writeEndpoint, byte[] buffer, int size)
        {
            // 读取实际需要的数据量
            int bytesRead = await stream.ReadAsync(buffer, 0, size);

            // 只发送实际读取的字节数
            writeEndpoint.Write(
                buffer,       // 数据缓冲区
                0,            // 偏移量
                bytesRead,    // 实际需要发送的长度
                Timeout,      // 超时时间
                out int actualTransferred
            );

            if (actualTransferred != bytesRead)
            {
                throw new Exception($"Failed to transfer block (sent {actualTransferred} of {bytesRead})");
            }
        }

        /// <summary>
        /// Upload data from <c>Stream</c> to device's buffer with progress reporting
        /// </summary>
        /// <param name="stream">Input data stream</param>
        /// <param name="progress">Progress reporter (optional)</param>
        public async Task UploadData(Stream stream, IProgress<double> progress = null)
        {
            var writeEndpoint = device.OpenEndpointWriter(WriteEndpointID.Ep01);
            var readEndpoint = device.OpenEndpointReader(ReadEndpointID.Ep01);
            
            long totalBytes = stream.Length;
            long transferredBytes = 0;
            var buffer = new byte[BLOCK_SIZE];

            await SendDataCommand(totalBytes);

            // Report initial progress
            progress?.Report(0.0);

            // Handle case where totalBytes is 0
            if (totalBytes == 0)
            {
                progress?.Report(100.0);
            }
            else
            {

                // Transfer full blocks
                while (transferredBytes + BLOCK_SIZE <= totalBytes)
                {
                    await TransferBlock(stream, writeEndpoint, buffer, BLOCK_SIZE);
                    transferredBytes += BLOCK_SIZE;

                    // Update progress
                    double progressPercentage = (double)transferredBytes / totalBytes * 100;
                    progress?.Report(progressPercentage);
                }

                // Transfer remaining partial block
                int remaining = (int)(totalBytes - transferredBytes);
                if (remaining > 0)
                {
                    
                    await TransferBlock(stream, writeEndpoint, buffer, remaining);
                    transferredBytes += remaining;

                    // Final progress update
                    progress?.Report(100.0);
                }
            }

            // Verify device response
            var resBuffer = new byte[64];
            readEndpoint.Read(resBuffer, Timeout, out _);

            string strBuffer = Encoding.ASCII.GetString(resBuffer);
            if (strBuffer.Length < HEADER_SIZE)
            {
                throw new Exception($"Invalid response from device: {strBuffer}");
            }

            string header = strBuffer.Substring(0, HEADER_SIZE);
            Status status = GetStatusFromString(header);

            if (status != Status.OKAY)
            {
                throw new Exception($"Invalid status: {strBuffer}");
            }
        }

        /// <summary>
        /// Upload data from file to device's buffer
        /// </summary>
        /// <param name="path">Path to file</param>
        public async Task UploadData(string path,IProgress<double> progress = null)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                await UploadData(stream,progress);
            }
        }
      
        public async Task<Response> FlashPartition(string partition, string filePath, IProgress<double> progress = null)
        {
            if (Sparse.IsSparseImage(filePath))
            {
                return await FlashSparseImage(partition, filePath, progress);
            }
            else
            {
                if (new FileInfo(filePath).Length < (1024L * 1024L * 1024L * 4L))
                {
                    return await FlashRawImage(partition, filePath, progress);
                }
                throw new Exception("Raw image larger than 4GB is not supported to flash!");
            }
        }
        public async Task<Response> FlashPartition(string partition, Stream fileStream, IProgress<double> progress = null)
        {
            if (Sparse.IsSparseImage(fileStream))
            {
                return await FlashSparseImage(partition, fileStream, progress);
            }
            else
            {
                if (fileStream.Length < (1024L * 1024L * 1024L * 4L))
                {
                    fileStream.Position = 0;
                    return await FlashRawImage(partition, fileStream, progress);
                }
                throw new Exception("Raw image larger than 4GB is not supported to flash!");
            }
        }

       

        public async Task<Response> FlashRawImage(string partition, Stream stream, IProgress<double> progress = null)
        {
            string slot;
            if (GetIsSolt(partition))
            {
                int maxSize = 1024 * 1024 * 1024;
                string MaxSize = GetMaxDownloadSize().Payload;
                if (MaxSize.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    MaxSize = MaxSize.Substring(2).Trim();
                    maxSize = Convert.ToInt32(MaxSize, 16);
                }
                else
                {
                    maxSize = Convert.ToInt32(MaxSize);
                }
                slot = GetCurrentSolt().Payload.Trim();
                if (GetIsLogical(partition, slot))
                {
                    ResizeLogicalPartition(partition, (int)stream.Length, slot);
                }
                await UploadData(stream, progress);
                return Command($"flash:{partition}_{slot}");
            }
            await UploadData(stream, progress);
            return Command($"flash:{partition}");

        }
            
        public async Task<Response> FlashRawImage(string partition, string filePath, IProgress<double> progress = null)
        {
            string slot;
            if (GetIsSolt(partition))
            {
                int maxSize = 1024 * 1024 * 1024;
                string MaxSize = GetMaxDownloadSize().Payload;
                if (MaxSize.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    MaxSize = MaxSize.Substring(2).Trim();
                    maxSize = Convert.ToInt32(MaxSize, 16);
                }
                else
                {
                    maxSize = Convert.ToInt32(MaxSize);
                }
                slot = GetCurrentSolt().Payload.Trim();
                if (GetIsLogical(partition, slot))
                {
                    ResizeLogicalPartition(partition, (int)new FileInfo(filePath).Length, slot);
                }
                await UploadData(filePath, progress);
                return Command($"flash:{partition}_{slot}");
            }
            await UploadData(filePath, progress);
            return Command($"flash:{partition}");
        }
        public async Task<Response> FlashSparseImage(string partition, Stream stream, IProgress<double> progress = null)
        {
            using BinaryReader br = new BinaryReader(stream, Encoding.Default, leaveOpen: true);
            using var sparse = new Sparse(br);

            // 获取设备允许的最大下载大小
            int maxSize = 1024 * 1024 * 1024;
            try
            {
                string MaxSize = GetMaxDownloadSize().Payload;
                if (MaxSize.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    MaxSize = MaxSize.Substring(2).Trim();
                    maxSize = Convert.ToInt32(MaxSize, 16);
                }
                else
                {
                    maxSize = Convert.ToInt32(MaxSize);
                }

            }
            catch
            {

            }

            Response lastResponse = null;
            long totalSourceSize = br.BaseStream.Length;
            long uploadedSoFar = 0;

            // createOutputStream: 返回可写的 MemoryStream
            // 使用临时文件流避免将整个片段缓存在内存中，防止大文件占用过多内存
            Func<int, Stream> createOutputStream = idx =>
            {
                // 创建临时文件，FileOptions.DeleteOnClose 在流关闭时会尝试删除临时文件
                string tmpPath = Path.GetTempFileName();
                return new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            };

            // onSegmentReady: 上层处理，上传并 flash
            async Task OnSegmentReady(int idx, Stream segStream)
            {
                // 把每个分段的内部进度映射为总进度：
                // total = (uploadedSoFar + segStream.Length * (p/100)) / totalSourceSize
                long segmentLength = segStream.Length;
                var segmentProgress = new Progress<double>(p =>
                {
                    if (totalSourceSize > 0)
                    {
                        double totalPercent = (uploadedSoFar + (p / 100.0) * segmentLength) / totalSourceSize * 100.0;
                        progress?.Report(totalPercent);
                    }
                });

                // segStream.Position 已由 SplitSparseAsync 重置为 0
                await UploadData(segStream, segmentProgress);

                // 上传完成，累加已上传字节并上报总进度
                uploadedSoFar += segmentLength;
                if (totalSourceSize > 0)
                {
                    progress?.Report((double)uploadedSoFar / totalSourceSize * 100.0);
                }

                // 执行 flash 命令
                lastResponse = Command($"flash:{partition}");
                if (lastResponse.Status != Status.OKAY)
                {
                    throw new Exception($"Failed to flash segment {idx}: {lastResponse.Payload}");
                }
            }

            await sparse.SplitSparseAsync(maxSize, createOutputStream, OnSegmentReady);

            return lastResponse ?? new Response(Status.OKAY, "No segments flashed");
        }


        public async Task<Response> FlashSparseImage(string partition, string filePath, IProgress<double> progress = null)
        {
            using BinaryReader br = new BinaryReader(File.OpenRead(filePath), Encoding.Default, leaveOpen: true);
            using var sparse = new Sparse(br);

            // 获取设备允许的最大下载大小
            int maxSize = 1024 * 1024 * 1024;
            try
            {
                string MaxSize = GetMaxDownloadSize().Payload;
                if (MaxSize.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    MaxSize = MaxSize.Substring(2).Trim();
                    maxSize = Convert.ToInt32(MaxSize, 16);
                }
                else
                {
                    maxSize = Convert.ToInt32(MaxSize);
                }

            }
            catch
            {

            }

            Response lastResponse = null;
            long totalSourceSize = br.BaseStream.Length;
            long uploadedSoFar = 0;

            // createOutputStream: 返回可写的 MemoryStream
            // 使用临时文件流避免将整个片段缓存在内存中，防止大文件占用过多内存
            Func<int, Stream> createOutputStream = idx =>
            {
                // 创建临时文件，FileOptions.DeleteOnClose 在流关闭时会尝试删除临时文件
                string tmpPath = Path.GetTempFileName();
                return new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            };

            // onSegmentReady: 上层处理，上传并 flash
            async Task OnSegmentReady(int idx, Stream segStream)
            {
                // 把每个分段的内部进度映射为总进度：
                // total = (uploadedSoFar + segStream.Length * (p/100)) / totalSourceSize
                long segmentLength = segStream.Length;
                var segmentProgress = new Progress<double>(p =>
                {
                    if (totalSourceSize > 0)
                    {
                        double totalPercent = (uploadedSoFar + (p / 100.0) * segmentLength) / totalSourceSize * 100.0;
                        progress?.Report(totalPercent);
                    }
                });

                // segStream.Position 已由 SplitSparseAsync 重置为 0
                await UploadData(segStream, segmentProgress);

                // 上传完成，累加已上传字节并上报总进度
                uploadedSoFar += segmentLength;
                if (totalSourceSize > 0)
                {
                    progress?.Report((double)uploadedSoFar / totalSourceSize * 100.0);
                }

                // 执行 flash 命令
                lastResponse = Command($"flash:{partition}");
                if (lastResponse.Status != Status.OKAY)
                {
                    throw new Exception($"Failed to flash segment {idx}: {lastResponse.Payload}");
                }
            }

            await sparse.SplitSparseAsync(maxSize, createOutputStream, OnSegmentReady);

            return lastResponse ?? new Response(Status.OKAY, "No segments flashed");
        }
        
        public Response GetMaxDownloadSize()
        {
            return Command("getvar:max-download-size");
        }
        public Response ResizeLogicalPartition(string partitionName,int size, string solt = "a")
        {
            return Command($"resize-logical-partition:{partitionName}_{solt}:{size}");
        }
        public Response GetPartitionSize(string partitionName, string solt = "a")
        {
            return Command($"getvar:partition-size:{partitionName}_{solt}");
        }
        public Response GetCurrentSolt()
        {
            return Command("getvar:current-slot");
        }
        public bool GetIsLogical(string partitionName,string solt="a")
        {
            if (Command($"getvar:is-logical:{partitionName}_{solt}").Payload.Trim()=="yes")
            {
                return true;
            }
            else
            {
                return false;
            }

        }
        public bool GetIsSolt(string partitionName)
        {
            if (Command($"getvar:has-slot:{partitionName}").Payload.Trim() == "yes")
            {
                return true;
            }
            else
            {
                return false;
            }
        }
        public async Task<Response> ErasePartition(string partition)
        {
            var response = Command($"erase:{partition}");
            return response;
        }

        /// <summary>
        /// Get list of available devices
        /// </summary>
        /// <returns>Array of serial numbers</returns>
        public static string[] GetDevices()
        {
            UsbDevice dev;
            var devices = new List<string>();
            var allDevices = UsbDevice.AllDevices;
            foreach (UsbRegistry usbRegistry in UsbDevice.AllDevices)
            {
                string devicePath = usbRegistry.DevicePath.ToLower();

                if (devicePath.Contains(targetGuid[0])|| devicePath.Contains(targetGuid[1]))
                {
                    if (usbRegistry.Open(out dev) && dev != null)
                    {

                        try
                        {
                            foreach (UsbConfigInfo config in dev.Configs)
                            {
                                foreach (UsbInterfaceInfo iface in config.InterfaceInfoList)
                                {
                                    if (((byte)iface.Descriptor.Class == 0xFF && iface.Descriptor.SubClass == 0x42 && iface.Descriptor.Protocol == 0x03)||((byte)iface.Descriptor.Class == 0xFF && iface.Descriptor.SubClass == 0xFF && iface.Descriptor.Protocol == 0x00))
                                    {
                                        devices.Add(dev.Info.SerialString);
                                    }
                                }

                            }
                        }
                        finally
                        {
                            dev.Close();
                        }
                    }

                }
            }

            return devices.ToArray();
        }

        /// <summary>
        /// Send command to device and read response.
        /// </summary>
        /// <param name="command">Command</param>
        /// <returns>Parsed response from device</returns>
        public Response Command(string command)
        {
            return Command(Encoding.ASCII.GetBytes(command));
        }

       
    }
}

































