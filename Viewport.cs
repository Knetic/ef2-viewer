using System.Numerics;
using System.Runtime.InteropServices;

namespace Ef2Viewer;

sealed class Viewport : Control
{
    private const uint ColorBuffer = 0x4000, DepthBuffer = 0x100;
    private const uint Modelview = 0x1700, Projection = 0x1701, Texture2D = 0x0DE1;
    private const uint Lighting = 0x0B50, AlphaTest = 0x0BC0, Light0 = 0x4000, Float = 0x1406;
    private IntPtr dc, context;
    private readonly Dictionary<string, uint> textures = new();
    private Paks? paks;
    private Scene? scene;
    private float time, yaw, pitch, distance = 5, radius = 1;
    private Vector3 target, pan, animationCenter;
    private Point lastMouse;
    private string? error;
    private bool textured = true, wireframe;
    public bool Textured { get => textured; set { textured = value; Invalidate(); } }
    public bool Wireframe { get => wireframe; set { wireframe = value; Invalidate(); } }

    public Viewport()
    {
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(19, 24, 34);
        TabStop = true;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var settings = base.CreateParams;
            settings.ClassStyle |= 0x20; // CS_OWNDC keeps a stable pixel format.
            return settings;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        error = null;
        dc = GL.GetDC(Handle);
        var format = new GL.PixelFormat { Size = (ushort)Marshal.SizeOf<GL.PixelFormat>(), Version = 1,
            Flags = 0x25, ColorBits = 32, DepthBits = 24 };
        int index = GL.ChoosePixelFormat(dc, ref format);
        if (dc == IntPtr.Zero || index == 0 || !GL.SetPixelFormat(dc, index, ref format))
        { error = "Could not set up the OpenGL pixel format."; return; }
        context = GL.wglCreateContext(dc);
        if (context == IntPtr.Zero || !GL.wglMakeCurrent(dc, context))
        { error = "Could not start OpenGL. A working Windows graphics driver is required."; return; }
        GL.glClearColor(0.068f, 0.085f, 0.12f, 1);
        GL.glEnable(0x0B71); // Depth test
        GL.glEnable(0x0BA1); // Normalize normals after model scale
        GL.glEnable(0x0B57); // Color material
        GL.glColorMaterial(0x0408, 0x1602);
        GL.glEnable(Light0);
        GL.glEnable(0x4001);
        GL.glFrontFace(0x0900); // Ritual triangle indices are clockwise.
        GL.glLightModeli(0x0B52, 1);
        GL.glLightfv(Light0, 0x1200, new[] { 0.46f, 0.46f, 0.46f, 1f });
        GL.glLightfv(Light0, 0x1201, new[] { 0.65f, 0.65f, 0.65f, 1f });
        GL.glLightfv(0x4001, 0x1201, new[] { 0.28f, 0.31f, 0.37f, 1f });
        GL.glAlphaFunc(0x0204, 0.35f); // GL_GREATER
        GL.glEnableClientState(0x8074);
        GL.glEnableClientState(0x8075);
        GL.glEnableClientState(0x8078);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (context != IntPtr.Zero)
        {
            ClearTextures();
            GL.wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
            GL.wglDeleteContext(context);
            context = IntPtr.Zero;
        }
        if (dc != IntPtr.Zero) { GL.ReleaseDC(Handle, dc); dc = IntPtr.Zero; }
        base.OnHandleDestroyed(e);
    }

    public void SetScene(Paks? archives, Scene? model)
    {
        paks = archives;
        scene = model;
        ClearTextures();
        time = 0;
        Fit();
    }

    private void ClearTextures()
    {
        if (context != IntPtr.Zero && textures.Count != 0 && GL.wglMakeCurrent(dc, context))
        {
            var ids = textures.Values.Where(id => id != 0).ToArray();
            if (ids.Length > 0) GL.glDeleteTextures(ids.Length, ids);
        }
        textures.Clear();
    }

    public void SetTime(float seconds) { time = seconds; Invalidate(); }

    public void Fit(bool resetOrbit = true)
    {
        var (min, max) = scene?.Bounds(time) ?? (new Vector3(-1), new Vector3(1));
        target = (min + max) / 2;
        animationCenter = scene?.AnimationCenter(time) ?? Vector3.Zero;
        radius = Math.Max(0.01f, Vector3.Distance(min, max) / 2);
        distance = radius * 2.85f;
        if (resetOrbit) { yaw = -0.53f; pitch = 0.19f; }
        pan = Vector3.Zero;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); Capture = true; lastMouse = e.Location; }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.Button == MouseButtons.None) return;
        int dx = e.X - lastMouse.X, dy = e.Y - lastMouse.Y;
        lastMouse = e.Location;
        if (e.Button == MouseButtons.Left)
        {
            yaw -= dx * 0.009f;
            pitch = Math.Clamp(pitch + dy * 0.009f, -1.54f, 1.54f);
        }
        else
        {
            var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, EyeDirection()));
            var up = Vector3.Cross(EyeDirection(), right);
            pan += (up * dy - right * dx) * (distance / Math.Max(Height, 1) * 0.8f);
        }
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        distance = Math.Clamp(distance * MathF.Pow(0.86f, e.Delta / 120f), radius * 0.025f, radius * 100);
        Invalidate();
    }

    private Vector3 EyeDirection() => new(MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch));

    protected override void OnPaint(PaintEventArgs e)
    {
        if (error != null || context == IntPtr.Zero || !GL.wglMakeCurrent(dc, context))
        {
            e.Graphics.Clear(BackColor);
            TextRenderer.DrawText(e.Graphics, error ?? "OpenGL is unavailable.", Font, ClientRectangle, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }
        if (Width <= 0 || Height <= 0) return;
        GL.glViewport(0, 0, Width, Height);
        GL.glClear(ColorBuffer | DepthBuffer);
        GL.glMatrixMode(Projection);
        GL.glLoadIdentity();
        double near = Math.Max(distance / 1800, 0.00001), aspect = Width / (double)Height;
        double vertical = Math.Tan(Math.PI / 8) * near / Math.Min(aspect, 1);
        GL.glFrustum(-vertical * aspect, vertical * aspect, -vertical, vertical, near, distance + radius * 30);
        GL.glMatrixMode(Modelview);
        GL.glLoadIdentity();
        GL.glLightfv(Light0, 0x1203, new[] { -0.3f, 0.65f, 1f, 0f });
        GL.glLightfv(0x4001, 0x1203, new[] { 0.5f, -0.4f, 0.7f, 0f });
        var focus = target + pan + (scene?.AnimationCenter(time) ?? Vector3.Zero) - animationCenter;
        LoadMatrix(Matrix4x4.CreateLookAt(focus + EyeDirection() * distance, focus, Vector3.UnitZ));
        GL.glPolygonMode(0x0408, wireframe ? 0x1B01u : 0x1B02u);
        if (!wireframe) GL.glEnable(Lighting); else GL.glDisable(Lighting);
        scene?.DrawAt(time, DrawPart);
        GL.SwapBuffers(dc);
    }

    private static unsafe void LoadMatrix(Matrix4x4 matrix) => GL.glLoadMatrixf(&matrix.M11);

    private unsafe void DrawPart(Vector3[] points, Vector3[] normals, Vector2[] uv, int[] indices, string? image, Matrix4x4 world)
    {
        if (points.Length == 0 || indices.Length == 0) return;
        GL.glPushMatrix();
        GL.glMultMatrixf(&world.M11);
        uint texture = textured && !wireframe && image != null ? BindTexture(image) : 0;
        if (texture != 0)
        {
            GL.glEnable(Texture2D);
            GL.glEnable(AlphaTest);
            GL.glBindTexture(Texture2D, texture);
            GL.glColor3f(1, 1, 1);
        }
        else
        {
            GL.glDisable(Texture2D);
            GL.glDisable(AlphaTest);
            GL.glColor3f(0.65f, 0.72f, 0.8f);
        }
        fixed (Vector3* p = points, n = normals)
        fixed (Vector2* u = uv)
        fixed (int* i = indices)
        {
            GL.glVertexPointer(3, Float, 0, p);
            GL.glNormalPointer(Float, 0, n);
            GL.glTexCoordPointer(2, Float, 0, u);
            GL.glDrawElements(4, indices.Length, 0x1405, i);
        }
        GL.glPopMatrix();
    }

    private unsafe uint BindTexture(string path)
    {
        if (textures.TryGetValue(path, out uint id)) return id;
        if (paks == null) return 0;
        try
        {
            var texture = Texture.Read(paks, path);
            var pixels = texture.Bgra;
            int visible = 0;
            for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] >= 90) visible++;
            // Some game materials store an effect mask in the alpha channel.
            if (visible < pixels.Length / 40 || path.Contains("-face."))
                for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            GL.glGenTextures(1, out id);
            GL.glBindTexture(Texture2D, id);
            GL.glTexParameteri(Texture2D, 0x2800, 0x2601);
            GL.glTexParameteri(Texture2D, 0x2801, 0x2601);
            fixed (byte* p = pixels) GL.glTexImage2D(Texture2D, 0, 0x1908, texture.Width, texture.Height, 0, 0x80E1, 0x1401, p);
            if (GL.glGetError() != 0) { GL.glDeleteTextures(1, new[] { id }); id = 0; }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or ExternalException) { id = 0; }
        textures[path] = id;
        return id;
    }

    private static unsafe class GL
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct PixelFormat
        {
            public ushort Size, Version;
            public uint Flags;
            public byte PixelType, ColorBits, RedBits, RedShift, GreenBits, GreenShift, BlueBits, BlueShift, AlphaBits, AlphaShift,
                AccumBits, AccumRedBits, AccumGreenBits, AccumBlueBits, AccumAlphaBits, DepthBits, StencilBits, AuxBuffers, LayerType, Reserved;
            public uint LayerMask, VisibleMask, DamageMask;
        }
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern int ChoosePixelFormat(IntPtr dc, ref PixelFormat format);
        [DllImport("gdi32.dll")] public static extern bool SetPixelFormat(IntPtr dc, int index, ref PixelFormat format);
        [DllImport("gdi32.dll")] public static extern bool SwapBuffers(IntPtr dc);
        [DllImport("opengl32.dll")] public static extern IntPtr wglCreateContext(IntPtr dc);
        [DllImport("opengl32.dll")] public static extern bool wglMakeCurrent(IntPtr dc, IntPtr context);
        [DllImport("opengl32.dll")] public static extern bool wglDeleteContext(IntPtr context);
        [DllImport("opengl32.dll")] public static extern void glViewport(int x, int y, int w, int h);
        [DllImport("opengl32.dll")] public static extern void glClearColor(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] public static extern void glClear(uint mask);
        [DllImport("opengl32.dll")] public static extern void glEnable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDisable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glEnableClientState(uint cap);
        [DllImport("opengl32.dll")] public static extern void glLightModeli(uint property, int value);
        [DllImport("opengl32.dll")] public static extern void glColorMaterial(uint face, uint mode);
        [DllImport("opengl32.dll")] public static extern void glLightfv(uint light, uint property, float[] values);
        [DllImport("opengl32.dll")] public static extern void glAlphaFunc(uint func, float reference);
        [DllImport("opengl32.dll")] public static extern void glMatrixMode(uint mode);
        [DllImport("opengl32.dll")] public static extern void glLoadIdentity();
        [DllImport("opengl32.dll")] public static extern void glFrustum(double left, double right, double bottom, double top, double near, double far);
        [DllImport("opengl32.dll")] public static extern void glLoadMatrixf(float* matrix);
        [DllImport("opengl32.dll")] public static extern void glMultMatrixf(float* matrix);
        [DllImport("opengl32.dll")] public static extern void glPushMatrix();
        [DllImport("opengl32.dll")] public static extern void glPopMatrix();
        [DllImport("opengl32.dll")] public static extern void glColor3f(float r, float g, float b);
        [DllImport("opengl32.dll")] public static extern void glPolygonMode(uint face, uint mode);
        [DllImport("opengl32.dll")] public static extern void glFrontFace(uint mode);
        [DllImport("opengl32.dll")] public static extern void glVertexPointer(int size, uint type, int stride, void* pointer);
        [DllImport("opengl32.dll")] public static extern void glNormalPointer(uint type, int stride, void* pointer);
        [DllImport("opengl32.dll")] public static extern void glTexCoordPointer(int size, uint type, int stride, void* pointer);
        [DllImport("opengl32.dll")] public static extern void glDrawElements(uint mode, int count, uint type, void* indices);
        [DllImport("opengl32.dll")] public static extern uint glGetError();
        [DllImport("opengl32.dll")] public static extern void glGenTextures(int count, out uint texture);
        [DllImport("opengl32.dll")] public static extern void glDeleteTextures(int count, uint[] textures);
        [DllImport("opengl32.dll")] public static extern void glBindTexture(uint target, uint texture);
        [DllImport("opengl32.dll")] public static extern void glTexParameteri(uint target, uint name, int value);
        [DllImport("opengl32.dll")] public static extern void glTexImage2D(uint target, int level, int format, int width, int height, int border, uint source, uint type, byte* data);
    }
}
