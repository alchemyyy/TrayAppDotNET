using BrightnessTrayAppDotNET.Models;
using TrayAppDotNETCommon.Serialization;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class SubdarkPersistenceTests
{
    // The curve side and the ramp marker only work across restarts: a lost side replays a crossing the user already
    // overrode, and a lost marker leaves a crashed instance's dimming on screen
    [Fact]
    public void SubdarkStateSurvivesARestart()
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), $"BrightnessTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            AppSettings settings = new()
            {
                SubdarkEnabled = true,
                SubdarkMaxDepth = 60,
                SubdarkCurveSide = SubdarkCurveSide.Below,
                SubdarkRampsApplied = true
            };
            TrayXmlSerializer.WriteFile(settingsPath, settings);

            AppSettings restored = AppSettings.ReadOrDefault<AppSettings>(settingsPath);

            Assert.True(restored.SubdarkEnabled);
            Assert.Equal(expected: 60, restored.SubdarkMaxDepth);
            Assert.Equal(SubdarkCurveSide.Below, restored.SubdarkCurveSide);
            Assert.True(restored.SubdarkRampsApplied);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    [Fact]
    public void AProfileKeepsSubdarkValuesAndItsCurvePermission()
    {
        string profilesPath = Path.Combine(Path.GetTempPath(), $"BrightnessTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            EnvironmentalCurve curve = new()
            {
                AllowSubdark = true,
                Brightness =
                [
                    new EnvironmentalCurvePoint { Time = 0.0, Value = -40.0 },
                    new EnvironmentalCurvePoint { Time = 1.0, Value = 60.0 }
                ]
            };
            ProfileCollection profiles = new()
            {
                Profiles =
                [
                    new BrightnessProfile
                    {
                        MonitorStates = [new MonitorState { EDIDKey = "edid:test", Brightness = -35 }],
                        EnvironmentalCurve = curve
                    }
                ]
            };
            TrayXmlSerializer.WriteFile(profilesPath, profiles);

            ProfileCollection restored = TrayXmlSerializer.ReadFile<ProfileCollection>(profilesPath);

            BrightnessProfile profile = Assert.Single(restored.Profiles);
            Assert.Equal(expected: -35, Assert.Single(profile.MonitorStates).Brightness);
            Assert.True(profile.EnvironmentalCurve.AllowSubdark);
            Assert.Equal(expected: -40.0, profile.EnvironmentalCurve.Brightness[0].Value);
        }
        finally
        {
            File.Delete(profilesPath);
        }
    }
}
