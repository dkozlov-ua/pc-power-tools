using System;
using System.ServiceProcess;
using PcPowerTools.Core;

namespace PcPowerTools.Service
{
    /// <summary>
    /// The Windows service: started at boot by the Service Control Manager as LocalSystem. It
    /// hears power status changes and wakes as power events, and sign-ins as session changes.
    /// </summary>
    internal sealed class PowerService : ServiceBase
    {
        private ServiceRuntime? _runtime;

        public PowerService()
        {
            ServiceName = ServiceProtocol.ServiceName;
            CanStop = true;
            CanShutdown = true;
            CanHandlePowerEvent = true;
            CanHandleSessionChangeEvent = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            try
            {
                _runtime = ServiceRuntime.ForService();
                _runtime.Start();
            }
            catch (Exception ex)
            {
                Log.Error($"PowerService: could not start: {ex}");
                ExitCode = 1;
                throw;
            }
        }

        protected override void OnStop() => StopRuntime();

        protected override void OnShutdown() => StopRuntime();

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            // A charger plugged in or out arrives as a status change; a wake as a resume.
            if (powerStatus is PowerBroadcastStatus.PowerStatusChange or PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend)
            {
                Log.Info($"PowerService: power event {powerStatus}.");
                _runtime?.PowerStatusChanged();
            }
            return true;
        }

        protected override void OnSessionChange(SessionChangeDescription changeDescription)
        {
            if (changeDescription.Reason == SessionChangeReason.SessionLogon) _runtime?.UserSignedIn(changeDescription.SessionId);
        }

        private void StopRuntime()
        {
            _runtime?.Dispose();
            _runtime = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) StopRuntime();
            base.Dispose(disposing);
        }
    }
}
