using System.Runtime.InteropServices;
using TrayAppDotNETCommon.Interop.WMI;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class WMIVariantTests
{
    [Fact]
    public void VariantHasTheNativeX64Size() =>
        Assert.Equal(expected: 24, Marshal.SizeOf<WMIVariant>());

    [Fact]
    public void NegativeSignedValuesAreNeverSignExtended()
    {
        WMIVariant i4 = new() { Vt = WMIVariant.VtI4, LVal = -1 };
        WMIVariant integer = new() { Vt = WMIVariant.VtInt, LVal = -5 };
        WMIVariant i8 = new() { Vt = WMIVariant.VtI8, LlVal = -2 };

        Assert.False(i4.TryGetUInt64(out _));
        Assert.False(integer.TryGetUInt64(out _));
        Assert.False(i8.TryGetUInt64(out _));
    }

    [Fact]
    public void UnsignedAndWideIntegersDecode()
    {
        Assert.True(new WMIVariant { Vt = WMIVariant.VtUi4, UlVal = 4_000_000_000 }.TryGetUInt64(out ulong ui4));
        Assert.Equal(expected: 4_000_000_000UL, ui4);
        Assert.True(new WMIVariant { Vt = WMIVariant.VtUi8, UllVal = ulong.MaxValue }.TryGetUInt64(out ulong ui8));
        Assert.Equal(ulong.MaxValue, ui8);
        Assert.True(new WMIVariant { Vt = WMIVariant.VtI4, LVal = 42 }.TryGetUInt32(out uint i4));
        Assert.Equal(expected: 42u, i4);
        Assert.False(new WMIVariant { Vt = WMIVariant.VtUi8, UllVal = ulong.MaxValue }.TryGetUInt32(out _));
    }

    [Fact]
    public void NumericStringsDecodeAsWMIUInt64()
    {
        IntPtr bstr = Marshal.StringToBSTR("17179869184");
        try
        {
            WMIVariant variant = new() { Vt = WMIVariant.VtBStr, BstrVal = bstr };
            Assert.True(variant.TryGetUInt64(out ulong value));
            Assert.Equal(expected: 17_179_869_184UL, value);
            Assert.True(variant.TryGetString(out string text));
            Assert.Equal(expected: "17179869184", text);
        }
        finally
        {
            Marshal.FreeBSTR(bstr);
        }
    }

    [Fact]
    public void ArraysAreRejected()
    {
        WMIVariant array = new() { Vt = WMIVariant.VtBStr | WMIVariant.VtArray, BstrVal = new IntPtr(1) };
        Assert.False(array.TryGetString(out _));
        Assert.False(new WMIVariant { Vt = WMIVariant.VtUi4 | WMIVariant.VtArray }.TryGetUInt64(out _));
    }

    [Fact]
    public void BooleansDecode()
    {
        Assert.True(new WMIVariant { Vt = WMIVariant.VtBool, BoolVal = -1 }.TryGetBoolean(out bool value));
        Assert.True(value);
    }

    [Fact]
    public void EnumerationStepsAreBoundedByTheTimeoutResult()
    {
        Assert.Equal(WMIEnumerationStep.Object, WMIConnection.ClassifyNext(hr: 0, returned: 1, new IntPtr(1)));
        Assert.Equal(WMIEnumerationStep.End, WMIConnection.ClassifyNext(hr: 1, returned: 0, IntPtr.Zero));
        Assert.Equal(
            WMIEnumerationStep.TimedOut,
            WMIConnection.ClassifyNext(WMINative.WbemSTimedOut, returned: 0, IntPtr.Zero));
        Assert.Equal(
            WMIEnumerationStep.Failed,
            WMIConnection.ClassifyNext(unchecked((int)0x80041003), returned: 0, IntPtr.Zero));
    }
}
