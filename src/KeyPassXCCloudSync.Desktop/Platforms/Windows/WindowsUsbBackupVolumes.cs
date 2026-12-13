using System.Globalization;
using System.Runtime.InteropServices;

namespace KeyPassXCCloudSync;

internal sealed partial class WindowsUsbBackupVolumes : IUsbBackupVolumes
{
    // The filesystem serial, not USB hardware identifiers; no WMI or administrator access.
    // A fixed drive is allowed because some USB SSDs and encrypted drives report Fixed.
    [LibraryImport("kernel32.dll",EntryPoint="GetVolumeInformationW",StringMarshalling=StringMarshalling.Utf16,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root,IntPtr volumeName,uint volumeNameSize,
        out uint serial,out uint maximumComponentLength,out uint flags,IntPtr filesystemName,uint filesystemNameSize);

    public UsbBackupVolume? Read(string root)
    {
        try
        {
            var drive=new DriveInfo(root);
            if(drive.DriveType is not (DriveType.Removable or DriveType.Fixed) || !drive.IsReady)return null;
            if(!GetVolumeInformation(drive.RootDirectory.FullName,IntPtr.Zero,0,out var serial,out _,out _,IntPtr.Zero,0) || serial==0)
                return null;
            return new(drive.RootDirectory.FullName,serial.ToString("X8",CultureInfo.InvariantCulture),drive.VolumeLabel);
        }
        catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
    }

    public UsbBackupVolume? Find(string serial)
    {
        UsbBackupVolume? found=null;
        foreach(var drive in DriveInfo.GetDrives())
        {
            var candidate=Read(drive.Name);
            if(candidate is null || !string.Equals(candidate.Serial,serial,StringComparison.OrdinalIgnoreCase))continue;
            if(found is not null)throw new IOException("More than one connected volume has the configured serial number.");
            found=candidate;
        }
        return found;
    }
}
