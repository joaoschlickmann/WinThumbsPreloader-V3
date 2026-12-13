#nullable enable
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Registers <c>schedule.*</c> WebView2 IPC commands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class ScheduleCommands
    {
        public static void Register(
            IDictionary<string, IpcCommandHandler> handlers,
            ScheduleService scheduleService)
        {
            handlers["schedule.getState"] = async req =>
                await Task.Run(() => scheduleService.GetState(), req.CancellationToken).ConfigureAwait(false);

            handlers["schedule.setEnabled"] = async req =>
            {
                bool enabled = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "enabled", false);
                return await Task.Run(() => scheduleService.SetTaskEnabled(enabled), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["schedule.saveTask"] = async req =>
            {
                IpcCommandContext.EnsurePayloadArraysWithinBound(req.Payload, req.HasPayload);
                var saveReq = IpcCommandContext.DeserializePayload<ScheduleSaveRequest>(req.Payload, req.HasPayload)
                    ?? new ScheduleSaveRequest();
                return await Task.Run(() => scheduleService.SaveTask(saveReq), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["schedule.deleteTask"] = async req =>
                await Task.Run(() => scheduleService.DeleteTask(), req.CancellationToken).ConfigureAwait(false);

            handlers["schedule.savePreferences"] = async req =>
            {
                bool driveSelection = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "driveSelectionEnabled", true);
                string driveSort = IpcCommandContext.GetString(req.Payload, req.HasPayload, "driveSortChoice", "Vertical");
                bool twentyFourHour = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "twentyFourHourMode", false);
                bool detailedTime = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "detailedTimeMode", false);
                return await Task.Run(
                    () => scheduleService.SaveDisplayPreferences(driveSelection, driveSort, twentyFourHour, detailedTime),
                    req.CancellationToken).ConfigureAwait(false);
            };

            handlers["schedule.resetPreferences"] = async req =>
                await Task.Run(() => scheduleService.ResetDisplayPreferences(), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["schedule.openTaskScheduler"] = async req =>
                await Task.Run(() => scheduleService.OpenWindowsTaskScheduler(), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["schedule.getProgress"] = async req =>
                await Task.Run(() => scheduleService.GetExecutionStatus(), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["schedule.runNow"] = async req =>
                await Task.Run(() => scheduleService.RunTaskNow(), req.CancellationToken).ConfigureAwait(false);

            handlers["schedule.stopRunning"] = async req =>
                await Task.Run(() => scheduleService.StopRunningTask(), req.CancellationToken).ConfigureAwait(false);
        }
    }
}
