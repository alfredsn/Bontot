using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Bontot
{
    /// <summary>
    /// Draws each video frame from its layers on the GPU: the background, the screen (fitted, optionally with
    /// rounded corners and a shadow) and the camera (cropped to its box, mirrored, round or rounded, with a border
    /// and a soft shadow). One full-screen pass of one pixel shader; edges are anti-aliased from a signed distance,
    /// and pictures that are made smaller are averaged over several taps so text doesn't shimmer.
    /// The shader is compiled at start-up with the compiler that ships with Windows (d3dcompiler_47.dll).
    /// </summary>
    internal sealed unsafe class RecCompose : IDisposable
    {
        const string Hlsl = @"
cbuffer P : register(b0)
{
    float4 Canvas;
    float4 Bg;
    float4 Rect[2];
    float4 Uv[2];
    float4 Look[2];
    float4 Edge[2];
    float4 Misc[2];
    float4 Order;
    float4 Pad;
    float4 Click[4];
};
Texture2D T0 : register(t0);
Texture2D T1 : register(t1);
SamplerState S : register(s0);

struct V { float4 pos : SV_Position; };

V vs(uint id : SV_VertexID)
{
    V o;
    float2 t = float2((id << 1) & 2, id & 2);
    o.pos = float4(t * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float box(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
}

float3 fetch(Texture2D t, float2 uv, float4 m)
{
    int n = (int)m.y;
    if (n <= 1) return t.SampleLevel(S, uv, 0).rgb;
    float3 acc = 0;
    [loop] for (int j = 0; j < n; j++)
    {
        [loop] for (int i = 0; i < n; i++)
        {
            float2 o = (float2(i, j) + 0.5) / n - 0.5;
            acc += t.SampleLevel(S, uv + o * m.zw, 0).rgb;
        }
    }
    return acc / (n * n);
}

float3 layer(int k, Texture2D t, float2 px, float3 under)
{
    float4 r = Rect[k];
    float4 lk = Look[k];
    if (lk.w <= 0.002 || r.z < 1 || r.w < 1) return under;
    float2 hb = r.zw * 0.5;
    float2 c = r.xy + hb;
    float rad = min(lk.x, min(hb.x, hb.y));
    float3 col = under;
    if (lk.z > 0.002)
    {
        float blur = max(6.0, min(r.z, r.w) * 0.09);
        float ds = box(px - c - float2(0, blur * 0.30), hb, rad);
        float a = lk.z * lk.w * 0.45 * (1 - smoothstep(-blur, blur, ds));
        col = lerp(col, float3(0, 0, 0), a);
    }
    float d = box(px - c, hb, rad);
    float cov = saturate(0.5 - d) * lk.w;
    if (cov <= 0) return col;
    float2 f = (px - r.xy) / r.zw;
    if (Misc[k].x > 0.5) f.x = 1 - f.x;
    float4 uv = Uv[k];
    float3 s = fetch(t, lerp(uv.xy, uv.zw, f), Misc[k]);
    if (lk.y > 0.01)
    {
        float inner = saturate(0.5 - (d + lk.y));
        float3 ring = lerp(s, Edge[k].rgb, Edge[k].a);
        s = lerp(ring, s, inner);
    }
    return lerp(col, s, cov);
}

float4 ps(V i) : SV_Target
{
    float2 px = i.pos.xy;
    float3 col = Bg.rgb;
    if (Order.x > 0.5)
    {
        col = layer(0, T0, px, col);
        col = layer(1, T1, px, col);
    }
    else
    {
        col = layer(1, T1, px, col);
        col = layer(0, T0, px, col);
    }
    // clicks: a ring in the accent colour that grows and fades, over a soft light fill
    [unroll] for (int k = 0; k < 4; k++)
    {
        float4 c = Click[k];
        if (c.w > 0.002)
        {
            float d = length(px - c.xy);
            float wid = max(1.5, c.z * 0.13);
            float ring = saturate(1 - abs(d - c.z) / wid);
            float fill = (1 - smoothstep(c.z * 0.55, c.z, d)) * 0.22;
            col = lerp(col, Order.yzw, saturate(ring * 0.95 + fill) * c.w);
        }
    }
    return float4(col, 1);
}
";

        /// <summary>One layer as the shader takes it: pixels on the video, the part of the source, and its look.</summary>
        public struct Layer
        {
            public RecGeometry.Placed Place;
            public double SrcW, SrcH;          // source texture size (for the minification taps)
            public double Border;              // pixels
            public uint BorderColor;           // ARGB
            public double Shadow, Opacity;
            public bool Mirror;
        }

        readonly IntPtr device, context;       // not owned
        readonly Action<string> log;
        IntPtr vs, ps, cb, sampler;
        IntPtr canvas, canvasRtv;
        IntPtr screenSrv;
        IntPtr camTex, camSrv;
        int camW, camH;
        readonly int w, h;
        readonly float[] consts = new float[4 * 18];
        readonly double[] clicks = new double[16];
        int clickCount;
        uint clickColor = 0xFF5CC8FF;

        public IntPtr Canvas { get { return canvas; } }
        public bool HasCamera { get { return camSrv != IntPtr.Zero; } }
        public int CameraWidth { get { return camW; } }
        public int CameraHeight { get { return camH; } }

        RecCompose(IntPtr device, IntPtr context, int w, int h, Action<string> log)
        {
            this.device = device; this.context = context; this.w = w; this.h = h; this.log = log;
        }

        /// <summary>The compositor for a video of w x h, or null when this machine can't run it (the recorder then
        /// falls back to the plain screen path).</summary>
        public static RecCompose TryCreate(IntPtr device, IntPtr context, int w, int h, Action<string> log)
        {
            var c = new RecCompose(device, context, w, h, log);
            try
            {
                c.Build();
                return c;
            }
            catch (Exception ex)
            {
                log("compositor not available: " + ex.Message);
                c.Dispose();
                return null;
            }
        }

        void Build()
        {
            IntPtr vsCode = Compile("vs", "vs_4_0"), psCode = Compile("ps", "ps_4_0");
            try
            {
                Com.Check(Vt<Com.FnPPPOutP>.At(device, 12)(device, Gpu.BlobPtr(vsCode), Gpu.BlobSize(vsCode), null, out vs), "Create the vertex shader");
                Com.Check(Vt<Com.FnPPPOutP>.At(device, 15)(device, Gpu.BlobPtr(psCode), Gpu.BlobSize(psCode), null, out ps), "Create the pixel shader");
            }
            finally { Com.Release(ref vsCode); Com.Release(ref psCode); }

            var bd = new D3D11_BUFFER_DESC { ByteWidth = (uint)(consts.Length * 4), Usage = 0, BindFlags = 0x4 /* constant buffer */ };
            Com.Check(Vt<Com.FnPPOutP>.At(device, 3)(device, &bd, null, out cb), "Create the shader constants");

            var sd = new D3D11_SAMPLER_DESC
            {
                Filter = 0x15 /* min/mag/mip linear */, AddressU = 3, AddressV = 3, AddressW = 3 /* clamp */,
                ComparisonFunc = 1, MaxAnisotropy = 1, MinLOD = 0, MaxLOD = float.MaxValue
            };
            Com.Check(Vt<Com.FnPOutP>.At(device, 23)(device, &sd, out sampler), "Create the sampler");

            var td = new D3D11_TEXTURE2D_DESC();
            td.Width = (uint)w; td.Height = (uint)h; td.MipLevels = 1; td.ArraySize = 1; td.Format = D3D.FormatBgra8;
            td.SampleCount = 1; td.Usage = 0; td.BindFlags = D3D.BindRenderTarget | D3D.BindShaderResource;
            Com.Check(D3D.CreateTexture2D(device, ref td, out canvas), "Create the video canvas");
            Com.Check(Vt<Com.FnPVOutP>.At(device, 9)(device, canvas, null, out canvasRtv), "Create the canvas target");
        }

        IntPtr Compile(string entry, string target)
        {
            byte[] src = Encoding.ASCII.GetBytes(Hlsl);
            IntPtr code, errors;
            int hr = Gpu.D3DCompile(src, (IntPtr)src.Length, "bontot", IntPtr.Zero, IntPtr.Zero, entry, target, 1u << 15 /* O3 */, 0, out code, out errors);
            if (hr < 0)
            {
                string msg = errors != IntPtr.Zero ? Marshal.PtrToStringAnsi(Gpu.BlobPtr(errors), (int)Gpu.BlobSize(errors)) : "";
                Com.Release(ref errors);
                throw new RecException(hr, "Compile the " + entry + " shader " + msg.Trim());
            }
            Com.Release(ref errors);
            return code;
        }

        /// <summary>The screen texture the next frames read from (again after the capture changed size).</summary>
        public void SetScreen(IntPtr tex)
        {
            Com.Release(ref screenSrv);
            Com.Check(Vt<Com.FnPVOutP>.At(device, 7)(device, tex, null, out screenSrv), "Read the screen on the GPU");
        }

        /// <summary>Uploads a camera picture (BGRA, top-down rows of <paramref name="pitch"/> bytes).</summary>
        public void UploadCamera(IntPtr data, int cw, int ch, int pitch)
        {
            if (cw != camW || ch != camH || camTex == IntPtr.Zero)
            {
                Com.Release(ref camSrv);
                Com.Release(ref camTex);
                var td = new D3D11_TEXTURE2D_DESC();
                td.Width = (uint)cw; td.Height = (uint)ch; td.MipLevels = 1; td.ArraySize = 1; td.Format = D3D.FormatBgra8;
                td.SampleCount = 1; td.Usage = 0; td.BindFlags = D3D.BindShaderResource;
                Com.Check(D3D.CreateTexture2D(device, ref td, out camTex), "Create the camera texture");
                Com.Check(Vt<Com.FnPVOutP>.At(device, 7)(device, camTex, null, out camSrv), "Read the camera on the GPU");
                camW = cw; camH = ch;
                log("camera texture " + cw + "x" + ch);
            }
            Vt<Com.VnUpdate>.At(context, 48)(context, camTex, 0, null, data, (uint)pitch, 0);
        }

        static int Taps(double srcPx, double dstPx)
        {
            if (dstPx < 1) return 1;
            double k = srcPx / dstPx;
            return k <= 1.05 ? 1 : (int)Math.Min(4, Math.Ceiling(k));
        }

        void Put(int at, double a, double b, double c, double d)
        {
            consts[at] = (float)a; consts[at + 1] = (float)b; consts[at + 2] = (float)c; consts[at + 3] = (float)d;
        }

        static void Rgba(uint argb, out double r, out double g, out double b, out double a)
        {
            a = ((argb >> 24) & 0xFF) / 255.0; r = ((argb >> 16) & 0xFF) / 255.0; g = ((argb >> 8) & 0xFF) / 255.0; b = (argb & 0xFF) / 255.0;
        }

        void PutLayer(int k, Layer l, bool present)
        {
            var p = l.Place;
            // float4 slots: Canvas 0, Bg 1, Rect 2-3, Uv 4-5, Look 6-7, Edge 8-9, Misc 10-11, Order 12
            Put((2 + k) * 4, p.X, p.Y, p.W, p.H);
            Put((4 + k) * 4, p.U0, p.V0, p.U1, p.V1);
            Put((6 + k) * 4, p.Radius, l.Border, l.Shadow, present ? l.Opacity : 0);
            double r, g, b, a;
            Rgba(l.BorderColor, out r, out g, out b, out a);
            Put((8 + k) * 4, r, g, b, a);
            double srcPxW = (p.U1 - p.U0) * l.SrcW, srcPxH = (p.V1 - p.V0) * l.SrcH;
            int taps = Math.Max(Taps(srcPxW, p.W), Taps(srcPxH, p.H));
            double fu = p.W > 0 ? (p.U1 - p.U0) / p.W : 0, fv = p.H > 0 ? (p.V1 - p.V0) / p.H : 0;
            Put((10 + k) * 4, l.Mirror ? 1 : 0, taps, fu, fv);
        }

        /// <summary>Click ripples for the next frame: up to four of (x, y, radius in canvas pixels, strength 0..1).</summary>
        public void SetClicks(double[] xyra, int n, uint color)
        {
            clickCount = Math.Min(4, n);
            Array.Copy(xyra, clicks, clickCount * 4);
            clickColor = color;
        }

        /// <summary>Draws one frame into <see cref="Canvas"/>.</summary>
        public void Render(uint background, Layer screen, Layer camera, bool cameraOnTop)
        {
            double r, g, b, a;
            Rgba(background, out r, out g, out b, out a);
            Put(0, w, h, 0, 0);
            Put(4, r, g, b, 1);
            PutLayer(0, screen, screenSrv != IntPtr.Zero);
            PutLayer(1, camera, camSrv != IntPtr.Zero);
            double cr, cg, cbl, ca;
            Rgba(clickColor, out cr, out cg, out cbl, out ca);
            Put(12 * 4, cameraOnTop ? 1 : 0, cr, cg, cbl);
            Put(13 * 4, 0, 0, 0, 0);
            for (int i = 0; i < 4; i++)
                if (i < clickCount) Put((14 + i) * 4, clicks[i * 4], clicks[i * 4 + 1], clicks[i * 4 + 2], clicks[i * 4 + 3]);
                else Put((14 + i) * 4, 0, 0, 0, 0);
            fixed (float* c = consts) Vt<Com.VnUpdate>.At(context, 48)(context, cb, 0, null, (IntPtr)c, 0, 0);

            IntPtr rtv = canvasRtv;
            Vt<Com.VnUPP>.At(context, 33)(context, 1, &rtv, IntPtr.Zero);                        // OMSetRenderTargets
            var vp = new D3D11_VIEWPORT { Width = w, Height = h, MaxDepth = 1 };
            Vt<Com.VnUP>.At(context, 44)(context, 1, &vp);                                          // RSSetViewports
            Vt<Com.VnPtr>.At(context, 43)(context, IntPtr.Zero);                                    // RSSetState: default
            Vt<Com.VnPPU>.At(context, 35)(context, IntPtr.Zero, null, 0xFFFFFFFF);                  // OMSetBlendState: none
            Vt<Com.VnPU>.At(context, 36)(context, IntPtr.Zero, 0);                                  // OMSetDepthStencilState: none
            Vt<Com.VnPtr>.At(context, 17)(context, IntPtr.Zero);                                    // IASetInputLayout: none
            Vt<Com.VnInt>.At(context, 24)(context, 4);                                              // triangle list
            Vt<Com.VnPPU>.At(context, 11)(context, vs, null, 0);                                    // VSSetShader
            Vt<Com.VnPPU>.At(context, 9)(context, ps, null, 0);                                     // PSSetShader
            IntPtr* views = stackalloc IntPtr[2];
            views[0] = screenSrv; views[1] = camSrv;
            Vt<Com.VnUUP>.At(context, 8)(context, 0, 2, views);                                     // PSSetShaderResources
            IntPtr smp = sampler, buf = cb;
            Vt<Com.VnUUP>.At(context, 10)(context, 0, 1, &smp);                                     // PSSetSamplers
            Vt<Com.VnUUP>.At(context, 16)(context, 0, 1, &buf);                                     // PSSetConstantBuffers
            Vt<Com.VnUU>.At(context, 13)(context, 3, 0);                                            // Draw
            // let go of everything, so the canvas can be read and the textures written without hazards
            views[0] = IntPtr.Zero; views[1] = IntPtr.Zero;
            Vt<Com.VnUUP>.At(context, 8)(context, 0, 2, views);
            Vt<Com.VnUPP>.At(context, 33)(context, 0, null, IntPtr.Zero);
        }

        public void Dispose()
        {
            Com.Release(ref camSrv); Com.Release(ref camTex);
            Com.Release(ref screenSrv);
            Com.Release(ref canvasRtv); Com.Release(ref canvas);
            Com.Release(ref sampler); Com.Release(ref cb);
            Com.Release(ref ps); Com.Release(ref vs);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_BUFFER_DESC { public uint ByteWidth; public int Usage; public uint BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_SAMPLER_DESC
    {
        public int Filter, AddressU, AddressV, AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy;
        public int ComparisonFunc;
        public float B0, B1, B2, B3;
        public float MinLOD, MaxLOD;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_VIEWPORT { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }

    internal static unsafe class Gpu
    {
        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
        public static extern int D3DCompile(byte[] src, IntPtr size, string name, IntPtr defines, IntPtr include,
            string entry, string target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);

        // ID3DBlob
        public static IntPtr BlobPtr(IntPtr blob) { return Vt<Com.FnRetP>.At(blob, 3)(blob); }
        public static IntPtr BlobSize(IntPtr blob) { return Vt<Com.FnRetP>.At(blob, 4)(blob); }
    }

    internal static unsafe partial class Com
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate IntPtr FnRetP(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnPVOutP(IntPtr self, IntPtr a, void* b, out IntPtr c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPPU(IntPtr self, IntPtr a, void* b, uint c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnUUP(IntPtr self, uint a, uint b, void* c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnUPP(IntPtr self, uint a, void* b, IntPtr c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnUP(IntPtr self, uint a, void* b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnUU(IntPtr self, uint a, uint b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPU(IntPtr self, IntPtr a, uint b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnPtr(IntPtr self, IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnInt(IntPtr self, int a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VnUpdate(IntPtr self, IntPtr dst, uint sub, void* box, IntPtr data, uint rowPitch, uint depthPitch);
    }
}
