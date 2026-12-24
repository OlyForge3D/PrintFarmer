// <copyright file="PrusaConnectLocalControlFixtures.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Text.Json;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Sanitized Prusa Connect Local v0.1.0-beta.4 fixtures for printer controls. The capability set is
/// the server's published CORE One (firmware 6.4.0-0) example, verbatim; identity fields are synthetic.
/// </summary>
internal static class PrusaConnectLocalControlFixtures
{
    public const string DeviceId = "11111111-2222-4333-8444-555555555555";

    /// <summary>
    /// The resolved capability set from upstream <c>internal/transport/http/httpapi/examplesdevices.go</c>
    /// (<c>exampleCapabilities</c>): verbs plus the <c>verb#argument</c> entries each accepts.
    /// </summary>
    public static readonly string[] CoreOneCapabilities =
    [
        "core.command.beep",
        "core.command.cancel_object",
        "core.command.cancel_object#id",
        "core.command.cancel_printer_ready",
        "core.command.create_folder",
        "core.command.create_folder#path",
        "core.command.delete_file",
        "core.command.delete_file#path",
        "core.command.delete_folder",
        "core.command.delete_folder#path",
        "core.command.dialog_action",
        "core.command.dialog_action#button",
        "core.command.dialog_action#dialog_id",
        "core.command.disable_steppers",
        "core.command.flash",
        "core.command.flash#path",
        "core.command.force_gcode",
        "core.command.force_gcode#gcode",
        "core.command.home",
        "core.command.home#axis",
        "core.command.load_filament",
        "core.command.load_filament#filament",
        "core.command.mesh_bed_leveling",
        "core.command.move",
        "core.command.move#feedrate",
        "core.command.move#x",
        "core.command.move#y",
        "core.command.move_e",
        "core.command.move_e#feedrate",
        "core.command.move_e#length",
        "core.command.move_z",
        "core.command.move_z#distance",
        "core.command.move_z#feedrate",
        "core.command.pause_print",
        "core.command.reset",
        "core.command.reset_printer",
        "core.command.resume_print",
        "core.command.send_file_info",
        "core.command.send_file_info#path",
        "core.command.send_gcode",
        "core.command.send_gcode#gcode",
        "core.command.send_info",
        "core.command.send_job_info",
        "core.command.send_job_info#job_id",
        "core.command.send_state_info",
        "core.command.set_addon_power",
        "core.command.set_addon_power#addon_power",
        "core.command.set_chamber_fan_target",
        "core.command.set_chamber_fan_target#chamber.fan_pwm_target",
        "core.command.set_chamber_led_intensity",
        "core.command.set_chamber_led_intensity#chamber.led_intensity",
        "core.command.set_chamber_target_temp",
        "core.command.set_chamber_target_temp#chamber.target_temp",
        "core.command.set_flow",
        "core.command.set_flow#flow",
        "core.command.set_bed_temperature",
        "core.command.set_bed_temperature#bed_temperature",
        "core.command.set_hostname",
        "core.command.set_hostname#hostname",
        "core.command.set_idle",
        "core.command.set_nozzle_temperature",
        "core.command.set_nozzle_temperature#nozzle_temperature",
        "core.command.set_printer_ready",
        "core.command.set_speed",
        "core.command.set_speed#speed",
        "core.command.set_token",
        "core.command.set_token#token",
        "core.command.set_tool_hardened",
        "core.command.set_tool_hardened#hardened",
        "core.command.set_tool_hardened#tool",
        "core.command.set_tool_high_flow",
        "core.command.set_tool_high_flow#high_flow",
        "core.command.set_tool_high_flow#tool",
        "core.command.set_tool_nozzle_diameter",
        "core.command.set_tool_nozzle_diameter#nozzle_diameter",
        "core.command.set_tool_nozzle_diameter#tool",
        "core.command.start_print",
        "core.command.start_print#path",
        "core.command.start_print#tool_mapping",
        "core.command.stop_print",
        "core.command.uncancel_object",
        "core.command.uncancel_object#id",
    ];

    /// <summary>
    /// Every request body the printer controls send, in <c>ControlWireContract</c> order, with the
    /// per-submission key redacted. Changing a verb, argument name or number format changes this.
    /// </summary>
    public const string ControlWireSnapshot = """
        home: {"verb":"core.command.home","key":"<key>"}
        home-xy: {"verb":"core.command.home","key":"<key>","args":{"axis":"XY"}}
        home-z: {"verb":"core.command.home","key":"<key>","args":{"axis":"Z"}}
        move-x: {"verb":"core.command.move","key":"<key>","args":{"feedrate":"3000","x":"10"}}
        move-xy-feed: {"verb":"core.command.move","key":"<key>","args":{"feedrate":"1200","x":"-0.1","y":"2.5"}}
        move-z: {"verb":"core.command.move_z","key":"<key>","args":{"distance":"-0.05","feedrate":"600"}}
        extrude: {"verb":"core.command.move_e","key":"<key>","args":{"length":"-5","feedrate":"300"}}
        nozzle: {"verb":"core.command.set_nozzle_temperature","key":"<key>","args":{"nozzle_temperature":"215"}}
        bed: {"verb":"core.command.set_bed_temperature","key":"<key>","args":{"bed_temperature":"60"}}
        speed: {"verb":"core.command.set_speed","key":"<key>","args":{"speed":"150"}}
        flow: {"verb":"core.command.set_flow","key":"<key>","args":{"flow":"95"}}
        chamber: {"verb":"core.command.set_chamber_target_temp","key":"<key>","args":{"chamber.target_temp":"45"}}
        """;

    /// <summary>
    /// A sanitized <c>GET /api/v1/devices/{id}/capabilities</c> answer shaped like upstream
    /// devicecapabilities.go; the chamber argument is omitted when <paramref name="chamberMaximum"/> is null.
    /// </summary>
    public static string CapabilityDescriptor(double? chamberMaximum, ulong epoch = 1, double? chamberMinimum = 0, string id = DeviceId, bool? profileMatched = true)
    {
        var arguments = new List<Dictionary<string, object?>>();
        if (chamberMaximum is not null)
        {
            var argument = new Dictionary<string, object?>
            {
                ["name"] = "chamber.target_temp",
                ["key"] = "core.command.set_chamber_target_temp#chamber.target_temp",
                ["type"] = "integer",
                ["required"] = true,
                ["maximum"] = chamberMaximum,
                ["unit"] = "celsius",
            };
            if (chamberMinimum is not null)
            {
                argument["minimum"] = chamberMinimum;
            }

            arguments.Add(argument);
        }

        var descriptor = new Dictionary<string, object?>
        {
            ["device_id"] = id,
            ["capability_epoch"] = epoch,
            ["capabilities"] = new object[]
            {
                new Dictionary<string, object?> { ["key"] = "core.command.home", ["arguments"] = Array.Empty<object>() },
                new Dictionary<string, object?> { ["key"] = "core.command.set_chamber_target_temp", ["arguments"] = arguments },
            },
        };
        if (profileMatched is not null)
        {
            descriptor["profile_matched"] = profileMatched;
        }

        return JsonSerializer.Serialize(descriptor);
    }

    /// <summary>A sanitized device record; <paramref name="callerVerbs"/> is omitted when null.</summary>
    public static string DeviceRecord(IEnumerable<string>? capabilities, IEnumerable<string>? callerVerbs = null, string id = DeviceId)
    {
        var record = new Dictionary<string, object?>
        {
            ["kind"] = "printer",
            ["id"] = id,
            ["name"] = "Synthetic CORE One",
            ["vendor"] = "Prusa",
            ["model"] = "COREONE",
            ["firmware"] = "6.4.0-0",
            ["serial"] = "SYNTHETIC0001",
            ["connected"] = true,
            ["capability_epoch"] = 1,
            ["actions"] = new[] { "observe", "operate" },
            ["state"] = new Dictionary<string, object> { ["/state"] = "IDLE" },
        };
        if (capabilities is not null)
        {
            record["capabilities"] = capabilities;
        }

        if (callerVerbs is not null)
        {
            record["verbs"] = callerVerbs;
        }

        return JsonSerializer.Serialize(record);
    }
}
