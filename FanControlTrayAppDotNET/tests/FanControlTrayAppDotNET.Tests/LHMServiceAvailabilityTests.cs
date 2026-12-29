using Avalonia.Threading;
using FanControlTrayAppDotNET.Models;
using FanControlTrayAppDotNET.Services;
using LibreHardwareMonitor.Hardware;
using Xunit;

namespace FanControlTrayAppDotNET.Tests;

public sealed class LHMServiceAvailabilityTests
{
    [Fact]
    public void ControlSensorsMissingAfterResumeAreReported()
    {
        HashSet<string> before = new(StringComparer.OrdinalIgnoreCase) { "Hub.Control.Fan_1", "Board.Control.Fan_1" };

        List<string> missing = LHMService.MissingControlKeys(before, ["board.control.fan_1"]);

        Assert.Equal(["Hub.Control.Fan_1"], missing);
        Assert.Empty(LHMService.MissingControlKeys(before, ["Hub.Control.Fan_1", "Board.Control.Fan_1", "New.Control.X"]));
    }

    [Fact]
    public void DetectionSurvivesZeroRPMAndRestartButDoesNotOverrideMissingControlsOrManualTags() =>
        AvaloniaTestHost.Run(() =>
        {
            using TempDirectory temp = new();
            string path = temp.Combine("settings.xml");
            LHMService.DiscoveredSource first = new("GPU.Control.GPU_Fan_1", "GPU", "GpuNvidia", "GPU Fan 1",
                DataSourceTypeEnum.Control, IsControl: true);
            LHMService.DiscoveredSource second = first with { Key = "GPU.Control.GPU_Fan_2", Name = "GPU Fan 2" };
            AppSettings settings = AppSettings.LoadOrDefault(path);
            using (LHMService service = new(Dispatcher.UIThread, settings))
            {
                service.ApplyDiscovery([first, second]);
                Fan fan = service.Fans[0];
                Assert.Equal(FanState.Detached, fan.CurrentState);
                foreach (float value in new[] { 0, -1, float.NaN, float.PositiveInfinity })
                {
                    service.PushSensorReadings([Reading(value)], nowMs: 1);
                    Assert.Equal(FanState.Detached, fan.CurrentState);
                }

                service.PushSensorReadings([Reading(850)], nowMs: 2);
                Assert.Equal(FanState.Normal, fan.CurrentState);
                service.PushSensorReadings([Reading(0)], nowMs: 3);
                Assert.Equal(FanState.Normal, fan.CurrentState);
                settings.Store!.Flush();
            }

            AppSettings restored = AppSettings.LoadOrDefault(path);
            using LHMService restarted = new(Dispatcher.UIThread, restored);
            restarted.ApplyDiscovery([second, first]);
            Fan known = restarted.Fans[1];
            Assert.Equal(FanState.Detached, restarted.Fans[0].CurrentState);
            Assert.Equal(FanState.Normal, known.CurrentState);
            Assert.Equal(0, known.CurrentRPM);
            Assert.False(known.HasRPMSensor);
            restarted.PushSensorReadings([Reading(0)], nowMs: 4);
            Assert.Equal(FanState.Normal, known.CurrentState);

            known.ForcedNonFunctioning = true;
            Assert.Equal(FanState.Detached, known.CurrentState);
            restarted.ApplyDiscovery([second]);
            Assert.Equal(FanState.Disabled, known.CurrentState);
            known.ForcedNonFunctioning = false;
            Assert.Equal(FanState.Disabled, known.CurrentState);
            restarted.ApplyDiscovery([first, second]);
            Assert.Equal(FanState.Normal, known.CurrentState);
            restored.Store!.Flush();

            static LHMService.SensorReading Reading(float rpm) =>
                new("GPU.Fan.GPU_Fan_1", "GPU", "GPU Fan 1", SensorType.Fan, rpm);
        });
}
