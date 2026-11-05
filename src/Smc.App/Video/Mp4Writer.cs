using System;
using System.Runtime.InteropServices;

namespace Smc.App.Video
{
    /// <summary>
    /// Writes an H.264 MP4 through Windows' own Media Foundation encoder, so there is nothing
    /// to ship or license (DESIGN.md 5.4). Frames are 32-bit BGRX, top row first, each shown
    /// for 1/fps s. Use from one thread; Finish() before Dispose() or the file is unplayable.
    /// </summary>
    internal sealed class Mp4Writer : IDisposable
    {
        private readonly IMFSinkWriter writer;
        private readonly int width;
        private readonly int height;
        private readonly int fps;
        private readonly int stream;
        private long frames;
        private bool finished;
        private bool started;

        public Mp4Writer(string path, int width, int height, int fps, int bitsPerSecond)
        {
            if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0) throw new ArgumentException("H.264 needs an even frame size, not " + width + " x " + height + ".");
            this.width = width;
            this.height = height;
            this.fps = fps;
            Check(MFStartup(MfVersion, MfStartupLite), "Media Foundation isn't available on this PC");
            started = true;
            try
            {
                Check(MFCreateSinkWriterFromURL(path, IntPtr.Zero, IntPtr.Zero, out writer), "Couldn't create " + path);

                var output = VideoType(MfVideoFormatH264);
                output.SetUINT32(MfMtAvgBitrate, bitsPerSecond);
                writer.AddStream(output, out stream);
                Marshal.ReleaseComObject(output);

                var input = VideoType(MfVideoFormatRgb32);
                input.SetUINT32(MfMtDefaultStride, width * 4); // positive: top row first
                writer.SetInputMediaType(stream, input, IntPtr.Zero);
                Marshal.ReleaseComObject(input);

                writer.BeginWriting();
            }
            catch
            {
                if (writer != null) Marshal.ReleaseComObject(writer);
                MFShutdown();
                started = false;
                throw;
            }
        }

        public long FramesWritten => frames;

        /// <summary>Appends one frame: width * height * 4 bytes, BGRX, top row first.</summary>
        public void Write(byte[] bgrx)
        {
            var length = width * height * 4;
            if (bgrx.Length < length) throw new ArgumentException("A frame needs " + length + " bytes.");
            Check(MFCreateMemoryBuffer(length, out var buffer), "Out of memory for a video frame");
            try
            {
                buffer.Lock(out var data, out _, out _);
                try { Marshal.Copy(bgrx, 0, data, length); }
                finally { buffer.Unlock(); }
                buffer.SetCurrentLength(length);

                Check(MFCreateSample(out var sample), "Out of memory for a video frame");
                try
                {
                    sample.AddBuffer(buffer);
                    // Times in 100 ns units, from the frame count so they never drift.
                    var start = frames * 10_000_000L / fps;
                    var end = (frames + 1) * 10_000_000L / fps;
                    sample.SetSampleTime(start);
                    sample.SetSampleDuration(end - start);
                    writer.WriteSample(stream, sample);
                }
                finally
                {
                    Marshal.ReleaseComObject(sample);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(buffer);
            }
            frames++;
        }

        /// <summary>Flushes the encoder and writes the MP4 index.</summary>
        public void Finish()
        {
            if (finished) return;
            finished = true;
            writer.FinalizeWriting();
        }

        public void Dispose()
        {
            if (!started) return;
            started = false;
            Marshal.ReleaseComObject(writer);
            MFShutdown();
        }

        private IMFMediaType VideoType(Guid subtype)
        {
            Check(MFCreateMediaType(out var type), "Couldn't describe the video");
            type.SetGUID(MfMtMajorType, MfMediaTypeVideo);
            type.SetGUID(MfMtSubtype, subtype);
            type.SetUINT32(MfMtInterlaceMode, MfVideoInterlaceProgressive);
            type.SetUINT64(MfMtFrameSize, Pack(width, height));
            type.SetUINT64(MfMtFrameRate, Pack(fps, 1));
            type.SetUINT64(MfMtPixelAspectRatio, Pack(1, 1));
            return type;
        }

        private static long Pack(int high, int low) => ((long)high << 32) | (uint)low;

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException(what + " (0x" + hr.ToString("X8") + ").", hr);
        }

        // ------------------------------------------------------------ Media Foundation interop
        // Only the methods used are declared by name; the "_" methods hold the vtable slots in
        // between (IMFAttributes has 30 methods before IMFMediaType's and IMFSample's own).

        private const int MfVersion = 0x00020070;      // MF_SDK_VERSION << 16 | MF_API_VERSION
        private const int MfStartupLite = 1;           // no network sources
        private const int MfVideoInterlaceProgressive = 2;

        private static readonly Guid MfMtMajorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MfMtSubtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MfMtAvgBitrate = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        private static readonly Guid MfMtInterlaceMode = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MfMtFrameSize = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MfMtFrameRate = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MfMtPixelAspectRatio = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static readonly Guid MfMtDefaultStride = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MfMediaTypeVideo = new Guid("73646976-0000-0010-8000-00aa00389b71");
        private static readonly Guid MfVideoFormatH264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
        private static readonly Guid MfVideoFormatRgb32 = new Guid("00000016-0000-0010-8000-00aa00389b71");

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int flags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFShutdown();

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IMFMediaType type);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateSample(out IMFSample sample);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMemoryBuffer(int maxLength, out IMFMediaBuffer buffer);

        [DllImport("mfreadwrite.dll", ExactSpelling = true)]
        private static extern int MFCreateSinkWriterFromURL([MarshalAs(UnmanagedType.LPWStr)] string url, IntPtr byteStream, IntPtr attributes, out IMFSinkWriter writer);

        [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType
        {
            // IMFAttributes 0-17: GetItem ... DeleteAllItems
            void _00(); void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08();
            void _09(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17();
            void SetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid key, int value);
            void SetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid key, long value);
            void _20(); // SetDouble
            void SetGUID([MarshalAs(UnmanagedType.LPStruct)] Guid key, [MarshalAs(UnmanagedType.LPStruct)] Guid value);
        }

        [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample
        {
            // IMFAttributes 0-29
            void _00(); void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09();
            void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18(); void _19();
            void _20(); void _21(); void _22(); void _23(); void _24(); void _25(); void _26(); void _27(); void _28(); void _29();
            void _30(); // GetSampleFlags
            void _31(); // SetSampleFlags
            void _32(); // GetSampleTime
            void SetSampleTime(long time);
            void _34(); // GetSampleDuration
            void SetSampleDuration(long duration);
            void _36(); // GetBufferCount
            void _37(); // GetBufferByIndex
            void _38(); // ConvertToContiguousBuffer
            void AddBuffer(IMFMediaBuffer buffer);
        }

        [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            void Lock(out IntPtr buffer, out int maxLength, out int currentLength);
            void Unlock();
            void _02(); // GetCurrentLength
            void SetCurrentLength(int length);
        }

        [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSinkWriter
        {
            void AddStream(IMFMediaType targetType, out int streamIndex);
            void SetInputMediaType(int streamIndex, IMFMediaType inputType, IntPtr encodingParameters);
            void BeginWriting();
            void WriteSample(int streamIndex, IMFSample sample);
            void _04(); // SendStreamTick
            void _05(); // PlaceMarker
            void _06(); // NotifyEndOfSegment
            void _07(); // Flush
            void FinalizeWriting(); // IMFSinkWriter::Finalize
        }
    }
}
