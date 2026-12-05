namespace TrayAppDotNETCommon.Interop;

/// <summary>
/// Turns the raw HID contact reports of a precision touchpad into whole scroll steps: two or more fingers moving
/// vertically, positive for upward movement. Windows never turns touchpad scrolling into wheel input that raw mouse
/// input or a low-level mouse hook sees, so the reports are the only way to observe it outside the focused window.
/// </summary>
internal sealed class PrecisionTouchpadScrollRecognizer
{
    private const int DefaultUnitsPerScrollStep = 90;

    private const int ReportByteCount = 12;
    private const int ReportId = 0x04;
    private const int MaxFrameGapMs = 200;
    private const int ActiveContactFlags = 0x03;

    private readonly bool[] _frameContactSeen = new bool[16];
    private bool _hasFrame;
    private ushort _frameScanTime;
    private int _frameContactCount;
    private double _frameYSum;
    private bool _hasLastFrame;
    private double _lastAverageY;
    private long _lastFrameTick;
    private double _accumulator;
    private int _unitsPerScrollStep;

    public PrecisionTouchpadScrollRecognizer(int unitsPerScrollStep = DefaultUnitsPerScrollStep) =>
        UnitsPerScrollStep = unitsPerScrollStep;

    public int UnitsPerScrollStep
    {
        get => _unitsPerScrollStep;
        set
        {
            int next = Math.Max(val1: 1, value);
            if (_unitsPerScrollStep == next) return;
            _unitsPerScrollStep = next;
            Reset();
        }
    }

    /// <summary>
    /// Feeds every HID report of one raw input packet read into <paramref name="buffer"/>; returns the whole steps
    /// they complete. Packets that are not HID complete none.
    /// </summary>
    public int Process(InputHelper.RawInputPacket packet, ReadOnlySpan<byte> buffer, long now)
    {
        int steps = 0;
        for (int reportIndex = 0; reportIndex < packet.HidReportCount; reportIndex++)
        {
            if (TryProcess(packet.HidReport(buffer, reportIndex), now, out int reportSteps))
                steps += reportSteps;
        }

        return steps;
    }

    private bool TryProcess(ReadOnlySpan<byte> report, long now, out int notches)
    {
        notches = 0;
        if (!TryDecodeReport(report, out TouchpadContactReport contact))
            return false;

        if (!_hasFrame || contact.ScanTime != _frameScanTime)
        {
            notches += CompleteFrame(now);
            StartFrame(contact.ScanTime);
        }

        AddReport(contact);
        return true;
    }

    public void Reset()
    {
        ClearFrame();
        _hasLastFrame = false;
        _lastAverageY = 0;
        _lastFrameTick = 0;
        _accumulator = 0;
    }

    private void StartFrame(ushort scanTime)
    {
        ClearFrame();
        _hasFrame = true;
        _frameScanTime = scanTime;
    }

    private void AddReport(TouchpadContactReport report)
    {
        if (!report.Active) return;
        if ((uint)report.ContactId >= _frameContactSeen.Length) return;
        if (_frameContactSeen[report.ContactId]) return;

        _frameContactSeen[report.ContactId] = true;
        _frameContactCount++;
        _frameYSum += report.Y;
    }

    private int CompleteFrame(long now)
    {
        if (!_hasFrame) return 0;

        int notches = 0;
        if (_frameContactCount >= 2)
        {
            double averageY = _frameYSum / _frameContactCount;
            if (_hasLastFrame && now - _lastFrameTick <= MaxFrameGapMs)
            {
                // Finger movement upward lowers the HID Y coordinate. Treat that as positive wheel delta.
                _accumulator += _lastAverageY - averageY;
                notches = DrainNotches();
            }
            else
                _accumulator = 0;

            _hasLastFrame = true;
            _lastAverageY = averageY;
            _lastFrameTick = now;
        }
        else
        {
            _hasLastFrame = false;
            _accumulator = 0;
        }

        ClearFrame();
        return notches;
    }

    private int DrainNotches()
    {
        int notches = 0;
        while (_accumulator >= _unitsPerScrollStep)
        {
            notches++;
            _accumulator -= _unitsPerScrollStep;
        }

        while (_accumulator <= -_unitsPerScrollStep)
        {
            notches--;
            _accumulator += _unitsPerScrollStep;
        }

        return notches;
    }

    private void ClearFrame()
    {
        if (_hasFrame)
            Array.Clear(_frameContactSeen);

        _hasFrame = false;
        _frameScanTime = 0;
        _frameContactCount = 0;
        _frameYSum = 0;
    }

    private static bool TryDecodeReport(ReadOnlySpan<byte> bytes, out TouchpadContactReport report)
    {
        report = default;
        if (bytes.Length < ReportByteCount || bytes[0] != ReportId) return false;

        int contactAndFlags = bytes[1];
        int flags = contactAndFlags & 0x0F;
        report = new TouchpadContactReport(
            contactAndFlags >> 4,
            (flags & ActiveContactFlags) == ActiveContactFlags,
            (ushort)(bytes[4] | (bytes[5] << 8)),
            (ushort)(bytes[6] | (bytes[7] << 8)));
        return true;
    }

    private readonly record struct TouchpadContactReport(
        int ContactId,
        bool Active,
        ushort Y,
        ushort ScanTime);
}
