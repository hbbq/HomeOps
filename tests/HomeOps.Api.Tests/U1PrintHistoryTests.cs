using System.Text.Json;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class U1PrintHistoryTests
{
    [Fact]
    public void ReadsTimedTerminalJobsWithMeasuredConsumptionAndJobMaterials()
    {
        var observed = DateTimeOffset.FromUnixTimeSeconds(1_770_000_000);
        using var document = JsonDocument.Parse("""
            {
                "jobs": [
                    {
                        "status": "completed", "filename": "folder/part.gcode",
                        "start_time": 1769999900.25, "end_time": 1769999960.75,
                        "total_duration": 60.5, "filament_used": 123.4,
                        "metadata": {
                            "filament_type": "[\"PLA\",\"PETG\",\"TPU\"]",
                            "filament_colors": ["#112233", "#3344aa", "#ffffff"],
                            "referenced_tools": [0, 1],
                            "filament_total": 150.1
                        }
                    },
                    {
                        "status": "klippy_disconnect", "filename": "folder/part.gcode",
                        "start_time": 1769999800, "end_time": 1769999810,
                        "metadata": {
                            "filament_type": "PETG;TPU;ASA",
                            "filament_colour": "#123456;#abc123;#222222",
                            "filament_used_mm": [0.0, 30.0, 0.0]
                        }
                    },
                    { "status": "in_progress", "filename": "active.gcode", "start_time": 1769999980 },
                    { "status": "interrupted", "filename": "untimed.gcode", "start_time": 1769999810 },
                    { "status": "completed", "filename": "old.gcode", "start_time": 1, "end_time": 2 }
                ]
            }
            """);

        var results = U1PrintHistory.ReadTerminalJobs(document.RootElement, observed);

        Assert.Collection(results, interrupted =>
        {
            Assert.Equal("interrupted", interrupted.State);
            Assert.Null(interrupted.FilamentMm);
            Assert.Equal(new[] { "TPU" }, interrupted.MaterialTypes);
            Assert.Equal(new[] { "#ABC123" }, interrupted.MaterialColors);
        }, completed =>
        {
            Assert.Equal("completed", completed.State);
            Assert.Equal("folder/part.gcode", completed.LocalName);
            Assert.Equal(observed.AddSeconds(-99.75), completed.StartedAt);
            Assert.Equal(observed.AddSeconds(-39.25), completed.FinishedAt);
            Assert.Equal(60.5, completed.DurationSeconds);
            Assert.Equal(123.4, completed.FilamentMm);
            Assert.Equal(new[] { "PLA", "PETG" }, completed.MaterialTypes);
            Assert.Equal(new[] { "#112233", "#3344AA" }, completed.MaterialColors);
        });
    }

    [Fact]
    public void ReadsLiveMeasuredFilamentAndOnlyTheRoutedPrintMaterial()
    {
        using var document = JsonDocument.Parse("""
            {
                "status": {
                    "print_stats": { "state": "printing", "filament_used": 20.25 },
                    "print_task_config": {
                        "filament_type": ["PLA", "PETG", "TPU", "ASA"],
                        "filament_color_rgba": ["000000ff", "112233ff", "aabbccff", "ffffffFF"],
                        "extruders_used": [false, false, true, false],
                        "auto_replenish_filament": true,
                        "extruders_replenished": [2, 1, 3, 3]
                    }
                }
            }
            """);

        var status = U1Status.Read(document.RootElement, DateTimeOffset.UnixEpoch);
        var materials = U1PrintMaterials.FromStatus(status);

        Assert.Equal(20.25, status.FilamentUsedMillimeters);
        Assert.Equal(new[] { "TPU" }, materials.Types);
        Assert.Equal(new[] { "#AABBCC" }, materials.Colors);
    }
}
