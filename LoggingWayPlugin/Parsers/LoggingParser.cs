using Google.Protobuf;
using LoggingWayPlugin.Proto;
using LoggingWayPlugin.Providers;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Windows;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading.Channels;
using System.Timers;
using static LoggingWayPlugin.Parsers.DamageParser;

namespace LoggingWayPlugin.Parsers
{
    public class LoggingParser : IDisposable
    {
        public IProvider _provider;
        private Configuration _config;
        private Plugin _plugin;

        public DateTime encounterStartTime { get; private set; }
        public DateTime encounterEndTime { get; private set; }
        public System.Timers.Timer encounterResetTimer { get; private set; }
        public bool encounterActive { get; private set; } = false;
        public string encounterId { get; private set; } = "";

        public string logpath { get; private set; } = "";
        public int encounterTimeoutMs { get; private set; } = 2000;

        /*private FileStream? _logStream;//Some notes:CodedOutPutstream will close the underlying stream when disposed
        private CodedOutputStream? _codedOutputStream;*/ //this should be moved to a proper LogManager that can do things like file cycling/schedulling
        private readonly CancellationTokenSource _cts = new();
        private LoggingwayManager _loggingwayManager;
        private UploadView _uploadView;
        private ConcurrentQueue<Proto.CombatEvent> _eventQueue = new ConcurrentQueue<Proto.CombatEvent>();
        public LoggingParser(IProvider provider, Configuration config,LoggingwayManager loggingwayManager,UploadView uploadView)
        {
            _provider = provider;
            _config = config;
            _uploadView = uploadView;
            _provider.OnNewCombatEvent += HandleNewCombatEvent;
            encounterTimeoutMs = config.EncounterEndDelayMs;
            _loggingwayManager = loggingwayManager;
            logpath = config.Logpath;
        }


        private void HandleNewCombatEvent(Proto.CombatEvent combatEvent)
        {
            if (!_config.EnableLoggingwayIntegration)
            {
                return; 
            }

            if (combatEvent.EventDataCase is CombatEvent.EventDataOneofCase.EncounterStart)
            {
                StartEncounter();
            }
            if (combatEvent.EventDataCase is CombatEvent.EventDataOneofCase.EncounterEnd)
            {
                _eventQueue.Enqueue(combatEvent);//enqueue the encounter end event so it gets included in the submission
                bool clear = combatEvent.EncounterEnd.Reason == EncounterEndKind.Clear ? true : false;
                EndEncounter(clear,combatEvent.EncounterEnd.CfcId);
            }
            if (encounterActive) //event can come through outside of encounters, which will throw an error either null writer or writing to a disposed stream
            {
                _eventQueue.Enqueue(combatEvent);
                //BatchAndSubmitEvents(proto);
            }

        }

        private void SubmitQueue(uint cfcid)
        {
            // Snapshot now, the next encounter start clears the queue while the upload may still be running
            var eventsToSubmit = _eventQueue.ToArray();
            _ = Task.Run(async () =>
            {
                try
                {
                    var reply = await _loggingwayManager.SubmitEncounter(eventsToSubmit, cfcid).ConfigureAwait(false);
                    if (_config.SendChatNotificationsOnUpload)
                    {
                        Service.ChatGui.Print($"[LoggingWay]Encounter uploaded for ranking at {UIHelpers.FormatUnixTime(reply.QueuedAt)}, Job ID:{reply.Jobid}");
                    }
                    _uploadView.BeginPolling(reply.Jobid);
                }
                catch (Exception ex)
                {
                    Service.Log.Error($"Error submitting combat events: {ex.Message}");
                    if (_config.SendChatNotificationsOnUpload)
                    {
                        Service.ChatGui.PrintError($"[LoggingWay]Encounter upload failed: {ex.Message}");
                    }
                }
            });
        }
        public void Dispose()
        {
            _provider.OnNewCombatEvent -= HandleNewCombatEvent;
        }

        public void StartEncounter()
        {
            encounterStartTime = DateTime.Now;
            encounterId = Utils.GetCurrentZoneName() + " " + encounterStartTime.ToString("HHmmss");
            encounterActive = true;
            //encounterResetTimer.Interval = encounterTimeoutMs;
            //encounterResetTimer.Start();
            _eventQueue.Clear();
            Service.Log.Verbose($"Encounter {encounterId} started.");
        }

        public void EndEncounter(bool clear,uint cfcid)
        {
            if (!encounterActive) {
                Service.Log.Error("End encounter event received but no encounter is active");//this might never be possible, have to investigate client state after a dc->reconnect
                return; //regardless this is an error state, next start encounter will reset everything
            }
            var encounterDuration = DateTime.Now - encounterStartTime;
            encounterActive = false;
            encounterEndTime = DateTime.Now;
            if (clear)
            {
                SubmitQueue(cfcid);
            }
            else
            {
                _eventQueue?.Clear();
            }
        }
    }
}
