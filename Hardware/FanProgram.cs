  //\\   OmenMon: Hardware Monitoring & Control Utility
 //  \\  Copyright © 2023-2024 Piotr Szczepański * License: GPL3
     //  https://omenmon.github.io/

using System;
using System.Collections.Generic;
using OmenMon.Hardware.Bios;
using OmenMon.Library;

namespace OmenMon.Hardware.Platform {

#region Data
    // Stores fan program data
    public class FanProgramData {

        // Fan mode to maintain while the program is running
        public BiosData.FanMode FanMode;

        // GPU power level to set when the program starts
        public BiosData.GpuPowerLevel GpuPower;

        // Stores the mapping of temperature thresholds
        // to fan levels for each fan
        public SortedDictionary<byte, byte[]> Level;

        // Fan program name
        public string Name;

        // Constructs a fan program data instance
        public FanProgramData(
            string name,
            BiosData.FanMode fanMode,
            BiosData.GpuPowerLevel gpuPower,
            SortedDictionary<byte, byte[]> level) {

            this.Name = name;
            this.FanMode = fanMode;
            this.GpuPower = gpuPower;
            this.Level = level;

        }

    }
#endregion

    // Stores fan program logic
    public class FanProgram {

#region Variables & Initialization
        // Status callback importance rating
        public enum Severity {
            Verbose,    // Only for reference
            Notice,     // Might be shown if possible
            Important   // Need to be shown to the user
        }

        // Callback method for status updates
        private Action<FanProgram.Severity, string> Callback;

        // GPU power data for the current program
        private BiosData.GpuPowerData GpuPowerData;

        // State flags
        public bool IsAlternate { get; private set; }
        public bool IsEnabled { get; private set; }
        public bool IsSuspended { get; private set; }

        // Last fan mode and GPU power data before the program started
        private BiosData.FanMode LastFanMode;
        private BiosData.GpuPowerData LastGpuPowerData;
        private Nullable<BiosData.FanMode> AppliedFanMode;
        private bool GpuPowerManaged;
        private BiosData.PowerPolicy CurrentPolicy;

        // Level list for the current program
        // to facilitate threshold look-ups
        private List<byte> Levels;

        // The threshold the last update settled on, so that a caller polling
        // more frequently than the program interval can spot a boundary being
        // crossed and re-apply immediately instead of waiting out the interval
        public byte LastLevel { get; private set; }

        // Name of the last running program
        private string Name;

        // Parent class reference
        private Platform Platform;

        // Constructs a fan program instance
        public FanProgram(
            Platform platform,
            Action<FanProgram.Severity, string> callback) {

            this.Callback = callback;
            this.GpuPowerData = default(BiosData.GpuPowerData);
            this.IsAlternate = false;
            this.IsEnabled = false;
            this.IsSuspended = false;
            this.LastFanMode = BiosData.FanMode.Default;
            this.LastGpuPowerData = default(BiosData.GpuPowerData);
            this.AppliedFanMode = null;
            this.GpuPowerManaged = false;
            this.CurrentPolicy = BiosData.PowerPolicy.Unconstrained;
            this.LastLevel = 0;
            this.Levels = new List<byte>();
            this.Name = "";
            this.Platform = platform;

        }
#endregion

#region Public Methods
        // Retrieves the name of the current fan program
        public string GetName() {

            return this.Name;

        }

        // Re-enable fan program
        // following a resume from suspend
        public bool Resume() {

            // Fail if no program active
            // or if not suspended
            if(!this.IsEnabled || !this.IsSuspended)
                return false;

            // Set the state flag
            this.IsSuspended = false;
            this.AppliedFanMode = null;

            // Update the program
            Update();

            // Report success
            return true;

        }

        // Starts a fan program given its name
        public bool Run(string name, bool isAlternate = false, bool strict = false) {
            if(!strict) return RunCore(name, isAlternate, false);
            try {
                return RunCore(name, isAlternate, true);
            } catch {
                // A failed takeover must never resume on a later monitoring tick.
                this.IsEnabled = false;
                this.IsAlternate = false;
                this.IsSuspended = false;
                Reset();
                throw;
            }
        }

        private bool RunCore(string name, bool isAlternate, bool strict) {

            // Note: no need to terminate
            // the previous program first, if any

            // Try to set up the new program
            // bail out if not succesful
            if(!Setup(name))
                return false;

            // Enable manual fan mode
            if(Config.FanLevelNeedManual)
                Platform.Fans.SetManual(true);

            // Set the alternate flag
            this.IsAlternate = isAlternate;

            // Set the state flag
            this.IsEnabled = true;

            // Refresh hardware power/adapter gating policy before applying writes
            this.CurrentPolicy = Platform.System.GetPowerPolicy(true);
            this.AppliedFanMode = null;
            this.GpuPowerManaged = false;

            // Save the last fan mode
            this.LastFanMode = Platform.Fans.GetMode();

            // Only read/manage GPU cTGP/PPAB on platforms whose adapter supports it
            if(this.CurrentPolicy.IsGpuPowerControlAllowed) {
                this.LastGpuPowerData = Platform.System.GetGpuPower();
                this.GpuPowerManaged = true;
            }

            if(!this.CurrentPolicy.IsPerformanceModeAllowed
                && Config.FanProgram[this.Name].FanMode != this.CurrentPolicy.ResolveFanMode(Config.FanProgram[this.Name].FanMode)) {
                Status(Severity.Important,
                    $"适配器功率不足 200W ({this.CurrentPolicy.EffectivePowerRating}W)，性能模式已降级为 Default");
            }
            if(!this.CurrentPolicy.IsGpuPowerControlAllowed
                && (this.GpuPowerData.CustomTgp != BiosData.GpuCustomTgp.Off
                    || this.GpuPowerData.Ppab != BiosData.GpuPpab.Off)) {
                Status(Severity.Important,
                    $"适配器功率不足 280W ({this.CurrentPolicy.EffectivePowerRating}W)，已跳过 cTGP/PPAB 写入");
            }

            // Update the program; safety takeovers require a strict first write.
            Update(strict);

            // Report success
            return true;

        }

        // Suspend the running fan program
        public bool Suspend() {

            // Fail if no program active
            // or if already suspended
            if(!this.IsEnabled || this.IsSuspended)
                return false;

            // Set the state flag
            this.IsSuspended = true;

            // Reset fan speed
            SetFanLevel(new byte[] { Byte.MaxValue, Byte.MaxValue } );

            // Disable manual fan mode
            if(Config.FanLevelNeedManual)
                Platform.Fans.SetManual(false);

            // Restore the previous fan mode
            UpdateFanMode(true, this.LastFanMode);

            // Restore the previous GPU power settings
            UpdateGpuPower(true, this.LastGpuPowerData);

            // Report success
            return true;

        }

        // Terminates the running fan program, if any is running
        public bool Terminate() {

            // Fail if no program active
            if(!this.IsEnabled)
                return false;

            // Stop scheduling writes even if hardware cleanup below fails.
            this.IsAlternate = false;
            this.IsEnabled = false;
            this.IsSuspended = false;

            // Reset fan speed
            SetFanLevel(new byte[] { Byte.MaxValue, Byte.MaxValue } );

            // Disable manual fan mode
            if(Config.FanLevelNeedManual)
                Platform.Fans.SetManual(false);

            // Restore the previous fan mode
            UpdateFanMode(true, this.LastFanMode);

            // Restore the previous GPU power settings
            UpdateGpuPower(true, this.LastGpuPowerData);

            // Reset data
            Reset();

            // Update the status
            Status(Severity.Notice, Config.Locale.Get(Config.L_PROG + "End"));

            // Report success
            return true;

        }

        // Updates the fan program, if any is running
        public bool Update(bool strict = false) {

            // Fail if no program active
            // or program is suspended
            if(!this.IsEnabled || this.IsSuspended)
                return false;

            // Find out the current maximum temperature,
            // the temperature level for the given temperature,
            // and the target fan levels for the given level
            byte temperature = Platform.GetMaxTemperature(true);
            byte level = GetTemperatureLevel(temperature);
            byte[] fans = GetFanLevel(level);

            // Remember the threshold in effect
            this.LastLevel = level;

            // Note: the above could all be accomplished with
            // a single nested call, except we also want to report
            Status(Severity.Notice,
                Config.Locale.Get(Config.L_PROG + "T") + Config.Locale.Get(Config.L_PROG + "SubMax") + " " 
                + Conv.GetString(temperature, 2, 10) + Config.Locale.Get(Config.L_UNIT + "Temperature") + " "
                + Config.Locale.Get(Config.L_PROG + "Lvl") + " " + Conv.GetString(level, 2, 10) + " "
                + Config.Locale.Get(Config.L_PROG + "Fans") + " "
                + Conv.GetString(fans[0], 2, 10) + ", " + Conv.GetString(fans[1], 2, 10));

            // Set fan levels
            if(strict) {
                if(!Platform.Fans.TrySetLevels(fans, out string diagnostic))
                    throw new InvalidOperationException("曲线首帧风扇等级写入未确认：" + diagnostic);
            } else {
                SetFanLevel(fans);
            }

            // Perform other updates only when target state changes (avoid spamming
            // 0x1A/0x22 every tick), while obeying hardware power gating rules
            UpdateFanMode();
            UpdateGpuPower();

            // Fan-mode setting resets the countdown,
            // thus no need to update in such case
            if(Config.FanProgramModeCheckFirst)
                UpdateCountdown();

            // Report success
            return true;

        }
#endregion

#region Private Methods
        // Obtains the fan levels for the given temperature level
        private byte[] GetFanLevel(byte level) {

            // Retrieve the value from the configuration data
            return Config.FanProgram[this.Name].Level[level];

        }

        // Obtains the program level for the given temperature
        private byte GetTemperatureLevel(byte temperature) {
            int value;

            // Nothing to search through
            if(this.Levels.Count == 0)
                return 0;

            // Binary-search the level list
            // If the result is non-negative, an index was found
            if((value = Levels.BinarySearch(temperature)) >= 0)

                // Return the item at the index directly
                return this.Levels[value];

            // The result is a bitwise complement of the next larger item index,
            // or the index of the last element of the list if no larger item exists
            else {

                // Step down to the threshold below the next larger one, staying
                // on the lowest threshold when the temperature is under every
                // one of them: a curve is not required to start at zero, and
                // indexing at -1 would otherwise throw and take the whole
                // program update down with it
                int index = ~value - 1;
                return this.Levels[index < 0 ? 0 : index];

            }

        }

        // Resolves which threshold a temperature falls into without applying
        // anything, so a caller polling more often than the program interval
        // can tell that a boundary has been crossed
        public byte GetLevel(byte temperature) {

            return GetTemperatureLevel(temperature);

        }

        // Resets the state data when terminating a program
        private void Reset() {

            // Clear the GPU power data
            this.GpuPowerData = default(BiosData.GpuPowerData);

            // Clear the last fan mode
            this.LastFanMode = BiosData.FanMode.Default;
            this.AppliedFanMode = null;
            this.GpuPowerManaged = false;

            // Note: do not clear the last program name since leaving it
            // is harmless, and also can be used to show a more meaningful
            // status message using GetName() even after the program ended

            // Clear the level keys
            this.Levels = new List<byte>();

        }

        // Set the fan levels to the given parameter
        private void SetFanLevel(byte[] level) {

            // Set the fan levels
            this.Platform.Fans.SetLevels(level);

            // Note: this does not currently handle the case when both fans are being set to 0
            // since this is not allowed by the hardware through this call, and would depend
            // on calling Fans.SetOff(true) instead; not implemented due to possible long-term
            // implications of the fans being switched off for extended periods of time

        }

        // Sets up a new fan program to be run
        private bool Setup(string name) {

            // Bail out if referring to a non-existent program
            if(!Config.FanProgram.ContainsKey(name))
                return false;

            // Set up the program name
            this.Name = name;

            // Set up the level keys
            this.Levels = new List<byte>(Config.FanProgram[this.Name].Level.Keys);

            // Set up the target GPU power data
            this.GpuPowerData = new BiosData.GpuPowerData(Config.FanProgram[this.Name].GpuPower);

            // Report success
            return true;

        }

        // Reports fan program status
        private void Status(Severity severity, string message) {

            // Report status via the callback method
            Callback(severity, message);

        }

        // Updates the fan manual mode countdown, optionally only if necessary
        public void UpdateCountdown(bool forceUpdate = false, bool skipZero = false) {
            int countdown = 1;

            // Avoid unnecessarily querying the countdown,
            // if an update is being forced regardless
            if(!forceUpdate)
                countdown = this.Platform.Fans.GetCountdown();

            // Optionally, do not update if no countdown
            if(skipZero && countdown == 0)
                return;

            // Skip if there still is enough time to do it
            // during the next update, unless forced not to
            if(forceUpdate
                || countdown
                    < (Config.UpdateProgramInterval
                        + Config.FanCountdownExtendThreshold))

               // Set the fan countdown
               this.Platform.Fans.SetCountdown(Config.FanCountdownExtendInterval);

        }

        // Updates the fan mode, optionally only if different than the desired target state
        private void UpdateFanMode(
            bool forceUpdate = false,
            BiosData.FanMode? mode = null) {

            // Re-evaluate power policy so AC/battery or adapter changes take effect
            this.CurrentPolicy = Platform.System.GetPowerPolicy();

            // Set the default mode if empty and clamp unsupported Performance mode
            BiosData.FanMode targetMode = this.CurrentPolicy.ResolveFanMode(
                mode ?? Config.FanProgram[this.Name].FanMode);

            bool needsUpdate = forceUpdate
                || (Config.FanProgramModeCheckFirst
                    ? this.Platform.Fans.GetMode() != targetMode
                    : (!this.AppliedFanMode.HasValue || this.AppliedFanMode.Value != targetMode));

            if(needsUpdate) {
                this.Platform.Fans.SetMode(targetMode);
                this.AppliedFanMode = targetMode;
            }

        }

        // Updates the GPU power, optionally only if different than the desired target state
        private void UpdateGpuPower(
            bool forceUpdate = false,
            BiosData.GpuPowerData? power = null) {

            // Never touch cTGP/PPAB when the system/adapter policy forbids it,
            // or when restoring a curve that never touched GPU power.
            if(power.HasValue && !this.GpuPowerManaged)
                return;

            this.CurrentPolicy = Platform.System.GetPowerPolicy();
            if(!this.CurrentPolicy.IsGpuPowerControlAllowed)
                return;

            BiosData.GpuPowerData target = power ?? this.GpuPowerData;

            // Compare against the actual target (not always this.GpuPowerData).
            if(forceUpdate
                || this.Platform.System.GetGpuCustomTgp() != target.CustomTgp
                || this.Platform.System.GetGpuPpab() != target.Ppab)

                // Set the GPU power
                this.Platform.System.SetGpuPower(target);

        }

#endregion
    }

}
