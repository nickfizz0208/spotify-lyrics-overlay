using System;
using System.Runtime.InteropServices;
using Windows.Graphics.Effects;
using Windows.UI.Composition;

// ABI from windows.graphics.effects.interop.h. No Win2D redistributable.
[ComVisible(true), Guid("2FC57384-A068-44D7-A331-30982FCF7177"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IGraphicsEffectD2D1Interop
{
    Guid GetEffectId();
    void GetNamedPropertyMapping([MarshalAs(UnmanagedType.LPWStr)] string name, out uint index, out uint mapping);
    uint GetPropertyCount();
    IntPtr GetProperty(uint index);
    IntPtr GetSource(uint index);
    uint GetSourceCount();
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class BlurEffect : IGraphicsEffect, IGraphicsEffectSource, IGraphicsEffectD2D1Interop
{
    public string Name { get; set; }
    private readonly float radius;
    private readonly CompositionEffectSourceParameter input = new CompositionEffectSourceParameter("Backdrop");
    public BlurEffect(float amount) { Name = "Gaussian"; radius = amount; }
    public Guid GetEffectId() { return new Guid("1feb6d69-2fe6-4ac9-8c58-1d7f93e7a6a5"); }
    public uint GetPropertyCount() { return 3; }
    public uint GetSourceCount() { return 1; }
    public IntPtr GetSource(uint index)
    {
        if (index != 0) throw new ArgumentOutOfRangeException("index");
        return Marshal.GetComInterfaceForObject(input, typeof(IGraphicsEffectSource));
    }
    public void GetNamedPropertyMapping(string name, out uint index, out uint mapping)
    {
        if (name != "BlurAmount") throw new ArgumentException("name");
        index = 0;
        mapping = 1;
    }

    // Return the native IPropertyValue rather than allowing .NET to unbox a scalar.
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string text, int length, out IntPtr value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr value);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out IntPtr value);
    private delegate int BoxSingle(IntPtr factory, float number, out IntPtr value);
    private delegate int BoxUInt(IntPtr factory, uint number, out IntPtr value);
    public IntPtr GetProperty(uint index)
    {
        if (index > 2) throw new ArgumentOutOfRangeException("index");
        const string type = "Windows.Foundation.PropertyValue";
        var iid = new Guid("629BDBC8-D932-4FF4-96B9-8D96C5C1E858");
        IntPtr name, factory = IntPtr.Zero, boxed;
        Marshal.ThrowExceptionForHR(WindowsCreateString(type, type.Length, out name));
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ref iid, out factory));
            // IInspectable + IPropertyValueStatics.CreateSingle / CreateUInt32.
            IntPtr method = Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory), (index == 0 ? 14 : 11) * IntPtr.Size);
            if (index == 0)
                Marshal.ThrowExceptionForHR(((BoxSingle)Marshal.GetDelegateForFunctionPointer(method, typeof(BoxSingle)))(factory, radius, out boxed));
            else
                Marshal.ThrowExceptionForHR(((BoxUInt)Marshal.GetDelegateForFunctionPointer(method, typeof(BoxUInt)))(factory, 1, out boxed));
            var property = new Guid("4bd682dd-7554-40e9-9a9b-82654ede7e62");
            IntPtr result;
            try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(boxed, ref property, out result)); return result; }
            finally { Marshal.Release(boxed); }
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            WindowsDeleteString(name);
        }
    }
}
