using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class ProcessScheduling
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemCpuSetInformation([Out] byte[] buffer, int length, out int returned, IntPtr process, uint flags);

    // On this single-group machine pick the allowed logical CPU with the lowest EfficiencyClass.
    public static (int index, int efficiency) PinToEfficientCpu(Process process)
    {
        GetSystemCpuSetInformation(null, 0, out int size, process.Handle, 0);
        var bytes = new byte[size];
        if (!GetSystemCpuSetInformation(bytes, size, out size, process.Handle, 0)) throw new Win32Exception();
        int selected = -1, lowest = int.MaxValue;
        long allowed = process.ProcessorAffinity.ToInt64();
        for (int pos = 0; pos < size;)
        {
            var item = bytes.AsSpan(pos);
            int length = BinaryPrimitives.ReadInt32LittleEndian(item);
            if (length < 8 || length > item.Length) throw new InvalidOperationException("Malformed CPU set");
            if (BinaryPrimitives.ReadInt32LittleEndian(item.Slice(4)) == 0 && length >= 20 &&
                BinaryPrimitives.ReadUInt16LittleEndian(item.Slice(12)) == 0)
            {
                int index = item[14], efficiency = item[18], flags = item[19];
                bool available = (flags & 2) == 0 || (flags & 4) != 0;
                if (available && index < 64 && (allowed & (1L << index)) != 0 && efficiency < lowest)
                {
                    selected = index;
                    lowest = efficiency;
                }
            }
            pos += length;
        }
        if (selected < 0) throw new InvalidOperationException("No eligible logical CPU");
        long mask = 1L << selected;
        process.ProcessorAffinity = new IntPtr(mask);
        if (process.ProcessorAffinity.ToInt64() != mask) throw new InvalidOperationException("Affinity mismatch");
        return (selected, lowest);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rate { public uint Flags, PerTenThousand; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr security, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Rate rate, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Rate rate, int size, out int written);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessInJob(IntPtr process, SafeFileHandle job, out bool member);

    public static SafeFileHandle ApplyTwoPercentJob(Process process)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception();
        const int cpuRateInformation = 15;
        var rate = new Rate { Flags = 5, PerTenThousand = 200 };
        int size = Marshal.SizeOf<Rate>();
        if (!SetInformationJobObject(job, cpuRateInformation, ref rate, size) ||
            !AssignProcessToJobObject(job, process.Handle) ||
            !QueryInformationJobObject(job, cpuRateInformation, out var actual, size, out _) ||
            !IsProcessInJob(process.Handle, job, out bool member)) throw new Win32Exception();
        if (!member || actual.Flags != rate.Flags || actual.PerTenThousand != rate.PerTenThousand)
            throw new InvalidOperationException("CPU cap mismatch");
        return job;
    }
}
