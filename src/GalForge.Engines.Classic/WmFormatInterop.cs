using System.Runtime.InteropServices;

namespace GalForge.Engines.Classic;

/// <summary>
/// Minimal Windows Media Format SDK (wmvcore.dll) COM interop used to reconstruct
/// an ASF/WMA container from xWMA packets and decode it to PCM.
/// Interface definitions follow the public Windows Media Format SDK headers
/// (wmsdkidl.h) and NAudio's MIT-licensed interop declarations.
/// </summary>
internal static class WmFormatNative
{
    internal static readonly Guid WmMediaTypeAudio = new("73647561-0000-0010-8000-00aa00389b71");
    internal const uint WmtVer90 = 0x00090000;
    internal const int WmtTypeBool = 3;
    internal const int WmtTypeDword = 0;
    internal const uint WmSfCleanpoint = 0x1;
    internal const int NS_E_NO_MORE_SAMPLES = unchecked((int)0xC00D0BCF);

    internal const ushort WaveFormatWmaudio2 = 0x0161;
    internal const ushort WaveFormatWmaudio3 = 0x0162;
    internal const ushort WaveFormatExtensible = 0xFFFE;

    [DllImport("wmvcore.dll", PreserveSig = true, ExactSpelling = true)]
    internal static extern int WMCreateProfileManager(out IWmProfileManager manager);

    [DllImport("wmvcore.dll", PreserveSig = true, ExactSpelling = true)]
    internal static extern int WMCreateWriter(IntPtr pUnkCert, out IWmWriter writer);

    [DllImport("wmvcore.dll", PreserveSig = true, ExactSpelling = true)]
    internal static extern int WMCreateSyncReader(IntPtr pUnkCert, uint dwRights, out IWmSyncReader reader);

    internal static void Check(int hr)
    {
        if (hr < 0)
            throw Marshal.GetExceptionForHR(hr) ?? new COMException($"Windows Media Format call failed (0x{hr:X8}).", hr);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct WaveFormatEx
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WmMediaType
{
    public Guid majortype;
    public Guid subtype;
    [MarshalAs(UnmanagedType.Bool)] public bool bFixedSizeSamples;
    [MarshalAs(UnmanagedType.Bool)] public bool bTemporalCompression;
    public uint lSampleSize;
    public Guid formattype;
    public IntPtr pUnk;
    public uint cbFormat;
    public IntPtr pbFormat;
}

[ComImport, Guid("E1CD3524-03D7-11d2-9EED-006097D2D7CF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INssBuffer
{
    void GetLength(out uint pdwLength);
    void SetLength(uint dwLength);
    void GetMaxLength(out uint pdwLength);
    void GetBuffer(out IntPtr ppdwBuffer);
    void GetBufferAndLength(out IntPtr ppdwBuffer, out uint pdwLength);
}

[ComImport, Guid("96406BCE-2B2B-11d3-B36B-00C04F6108FF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmMediaProps
{
    void GetType(out Guid pguidType);
    void GetMediaType(IntPtr pType, ref int pcbType);
    void SetMediaType(ref WmMediaType pType);
}

[ComImport, Guid("96406BDC-2B2B-11d3-B36B-00C04F6108FF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmStreamConfig
{
    void GetStreamType(out Guid pguidStreamType);
    void GetStreamNumber(out ushort pwStreamNum);
    void SetStreamNumber(ushort wStreamNum);
    void GetStreamName(IntPtr pwszStreamName, ref ushort pcchStreamName);
    void SetStreamName([MarshalAs(UnmanagedType.LPWStr)] string pwszStreamName);
    void GetConnectionName(IntPtr pwszInputName, ref ushort pcchInputName);
    void SetConnectionName([MarshalAs(UnmanagedType.LPWStr)] string pwszInputName);
    void GetBitrate(out uint pdwBitrate);
    void SetBitrate(uint pdwBitrate);
    void GetBufferWindow(out uint pmsBufferWindow);
    void SetBufferWindow(uint msBufferWindow);
}

[ComImport, Guid("96406BDB-2B2B-11d3-B36B-00C04F6108FF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmProfile
{
    void GetVersion(out uint pdwVersion);
    void GetName(IntPtr pwszName, ref uint pcchName);
    void SetName([MarshalAs(UnmanagedType.LPWStr)] string pwszName);
    void GetDescription(IntPtr pwszDescription, ref uint pcchDescription);
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pwszDescription);
    void GetStreamCount(out uint pcStreams);
    void GetStream(uint dwStreamIndex, out IWmStreamConfig ppConfig);
    void GetStreamByNumber(ushort wStreamNum, out IWmStreamConfig ppConfig);
    void RemoveStream(IWmStreamConfig pConfig);
    void RemoveStreamByNumber(ushort wStreamNum);
    void AddStream([MarshalAs(UnmanagedType.Interface)] IWmStreamConfig pConfig);
    void ReconfigStream([MarshalAs(UnmanagedType.Interface)] IWmStreamConfig pConfig);
    void CreateNewStream(ref Guid guidStreamType, out IWmStreamConfig ppConfig);
    void GetMutualExclusionCount(out uint pcME);
    void GetMutualExclusion(uint dwMEIndex, out IntPtr ppME);
    void RemoveMutualExclusion(IntPtr pME);
    void AddMutualExclusion(IntPtr pME);
    void CreateNewMutualExclusion(out IntPtr ppME);
}

[ComImport, Guid("d16679f2-6ca0-472d-8d31-2f5d55aee155"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmProfileManager
{
    void CreateEmptyProfile(uint dwVersion, out IWmProfile ppProfile);
    void LoadProfileByID(ref Guid guidProfile, out IWmProfile ppProfile);
    void LoadProfileByData([MarshalAs(UnmanagedType.LPWStr)] string pwszProfile, out IWmProfile ppProfile);
    void SaveProfile([MarshalAs(UnmanagedType.Interface)] IWmProfile pIWMProfile, IntPtr pwszProfile, ref uint pdwLength);
    void GetSystemProfileCount(out uint pcProfiles);
    void LoadSystemProfile(uint dwProfileIndex, out IWmProfile ppProfile);
}

[ComImport, Guid("7E51F487-4D93-4F98-8AB4-27D0565ADC51"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmCodecInfo3
{
    // IWMCodecInfo
    void GetCodecInfoCount(ref Guid guidType, out int pcCodecs);
    void GetCodecFormatCount(ref Guid guidType, int dwCodecIndex, out int pcFormat);
    void GetCodecFormat(ref Guid guidType, int dwCodecIndex, int dwFormatIndex, out IWmStreamConfig ppIStreamConfig);
    // IWMCodecInfo2
    void GetCodecName(ref Guid guidType, int dwCodecIndex, IntPtr wszName, ref int pcchName);
    void GetCodecFormatDesc(ref Guid guidType, int dwCodecIndex, int dwFormatIndex, out IWmStreamConfig ppIStreamConfig, IntPtr wszDesc, ref int pcchDesc);
    // IWMCodecInfo3
    void GetCodecFormatProp(ref Guid guidType, int dwCodecIndex, int dwFormatIndex, [MarshalAs(UnmanagedType.LPWStr)] string pszName, out int pType, IntPtr pValue, ref int pdwSize);
    void GetCodecProp(ref Guid guidType, int dwCodecIndex, [MarshalAs(UnmanagedType.LPWStr)] string pszName, out int pType, IntPtr pValue, ref int pdwSize);
    void SetCodecEnumerationSetting(ref Guid guidType, int dwCodecIndex, [MarshalAs(UnmanagedType.LPWStr)] string pszName, int type, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pValue, int dwSize);
    void GetCodecEnumerationSetting(ref Guid guidType, int dwCodecIndex, [MarshalAs(UnmanagedType.LPWStr)] string pszName, out int pType, IntPtr pValue, ref int pdwSize);
}

[ComImport, Guid("96406BD4-2B2B-11d3-B36B-00C04F6108FF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmWriter
{
    void SetProfileByID(ref Guid guidProfile);
    void SetProfile([MarshalAs(UnmanagedType.Interface)] IWmProfile pProfile);
    void SetOutputFilename([MarshalAs(UnmanagedType.LPWStr)] string pwszFilename);
    void GetInputCount(out uint pcInputs);
    void GetInputProps(uint dwInputNum, out IntPtr ppInput);
    void SetInputProps(uint dwInputNum, IntPtr pInput);
    void GetInputFormatCount(uint dwInputNumber, out uint pcFormats);
    void GetInputFormat(uint dwInputNumber, uint dwFormatNumber, out IntPtr pProps);
    void BeginWriting();
    void EndWriting();
    void AllocateSample(uint dwSampleSize, out INssBuffer ppSample);
    void WriteSample(uint dwInputNum, ulong cnsSampleTime, uint dwFlags, [MarshalAs(UnmanagedType.Interface)] INssBuffer pSample);
    void Flush();
}

[ComImport, Guid("96406BE3-2B2B-11d3-B36B-00C04F6108FF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmWriterAdvanced
{
    void GetSinkCount(out uint pcSinks);
    void GetSink(uint dwSinkNum, out IntPtr ppSink);
    void AddSink(IntPtr pSink);
    void RemoveSink(IntPtr pSink);
    void WriteStreamSample(ushort wStreamNum, ulong cnsSampleTime, uint msSampleSendTime, ulong cnsSampleDuration, uint dwFlags, [MarshalAs(UnmanagedType.Interface)] INssBuffer pSample);
    void SetLiveSource([MarshalAs(UnmanagedType.Bool)] bool fIsLiveSource);
    void IsRealTime([MarshalAs(UnmanagedType.Bool)] out bool pfRealTime);
    void GetWriterTime(out ulong pcnsCurrentTime);
    void GetStatistics(ushort wStreamNum, out IntPtr pStats);
    void SetSyncTolerance(uint msWindow);
    void GetSyncTolerance(out uint pmsWindow);
}

[ComImport, Guid("9397f121-7705-4dc9-b049-98b698188414"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWmSyncReader
{
    void Open([MarshalAs(UnmanagedType.LPWStr)] string pwszFilename);
    void Close();
    void SetRange(ulong cnsStartTime, long cnsDuration);
    void SetRangeByFrame(ushort wStreamNum, ulong qwFrameNumber, long cFramesToRead);
    [PreserveSig]
    int GetNextSample(ushort wStreamNum, out INssBuffer ppSample, out ulong pcnsSampleTime, out ulong pcnsDuration,
        out uint pdwFlags, out uint pdwOutputNum, out ushort pwStreamNum);
    void SetStreamsSelected(ushort cStreamCount, IntPtr pwStreamNumbers, IntPtr pSelections);
    void GetStreamSelected(ushort wStreamNum, out int pSelection);
    void SetReadStreamSamples(ushort wStreamNum, [MarshalAs(UnmanagedType.Bool)] bool fCompressed);
    void GetReadStreamSamples(ushort wStreamNum, [MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
    void GetOutputSetting(uint dwOutputNum, [MarshalAs(UnmanagedType.LPWStr)] string pszName, out int pType, IntPtr pValue, ref ushort pcbLength);
    void SetOutputSetting(uint dwOutputNum, [MarshalAs(UnmanagedType.LPWStr)] string pszName, int type, IntPtr pValue, ushort cbLength);
    void GetOutputCount(out uint pcOutputs);
    void GetOutputProps(uint dwOutputNum, out IWmMediaProps ppOutput);
    void SetOutputProps(uint dwOutputNum, [MarshalAs(UnmanagedType.Interface)] IWmMediaProps pOutput);
    void GetOutputFormatCount(uint dwOutputNum, out uint pcFormats);
    void GetOutputFormat(uint dwOutputNum, uint dwFormatNum, out IWmMediaProps ppProps);
    void GetOutputNumberForStream(ushort wStreamNum, out uint pdwOutputNum);
    void GetStreamNumberForOutput(uint dwOutputNum, out ushort pwStreamNum);
    void GetMaxOutputSampleSize(uint dwOutput, out uint pcbMax);
    void GetMaxStreamSampleSize(ushort wStream, out uint pcbMax);
    void OpenStream(IntPtr pStream);
}
