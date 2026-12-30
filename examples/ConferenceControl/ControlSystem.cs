using System;
using System.IO;
using System.Linq;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using TelevicConfero;

namespace ConferenceControl
{
    /// <summary>
    /// Exemple : un Confidea WAP G4 pilote depuis la console de l'automate.
    /// Le fichier /user/televic.txt contient deux lignes : IP, jeton API.
    /// </summary>
    public class ControlSystem : CrestronControlSystem
    {
        private const string Help =
            "conf mic <n> on|off|role <n> delegate|vip|chairperson|listener|battery|mute|clear|vol <dB>|rec on|rec off|meeting on|meeting off|units off|status";

        private ConferoSystem _conference;

        public override void InitializeSystem()
        {
            try
            {
                string[] settings = File.ReadAllLines("/user/televic.txt");
                var api = new ConferoApi(settings[0].Trim(), settings[1].Trim());
                _conference = new ConferoSystem(api, message => ErrorLog.Notice("Televic : {0}", message));
                _conference.StateChanged += () =>
                {
                    // Mettre a jour ici les retours de la dalle
                };
                _conference.SeatChanged += seat =>
                {
                    // Exemple avec une camera PTZ : rappeler le preset de la place qui parle
                    // if (seat.MicrophoneOn) _camera.RecallPreset(seat.Number);
                };
                _conference.BatteryLow += unit => ErrorLog.Notice(
                    "Televic : batterie faible, place {0}, {1} %", unit.SeatNumber, unit.Battery);
                _conference.Start();

                CrestronEnvironment.ProgramStatusEventHandler += type =>
                {
                    if (type == eProgramStatusEventType.Stopping) _conference.Dispose();
                };
                CrestronConsole.AddNewConsoleCommand(Command, "conf", Help, ConsoleAccessLevelEnum.AccessOperator);
            }
            catch (Exception error)
            {
                ErrorLog.Error("Televic : {0}", error);
            }
        }

        private void Command(string arguments)
        {
            string[] w = (arguments ?? "").Trim().ToLowerInvariant().Split(' ');
            int number = 0;
            SeatRole role = SeatRole.Delegate;
            bool isNumber = w.Length > 1 && int.TryParse(w[1], out number);
            bool on = w[w.Length - 1] == "on";

            if (w[0] == "mic" && isNumber && w.Length == 3) _conference.SetMicrophone(number, on);
            else if (w[0] == "role" && isNumber && w.Length == 3 && Enum.TryParse(w[2], true, out role)
                     && Enum.IsDefined(typeof(SeatRole), role)) _conference.SetRole(number, role);
            else if (w[0] == "battery")
                foreach (Unit unit in _conference.Units.OrderBy(unit => unit.SeatNumber))
                    CrestronConsole.PrintLine("Place {0} : {1} %, {2} min, en ligne : {3} ({4})",
                        unit.SeatNumber, unit.Battery, unit.MinutesLeft, unit.IsOnline, unit.Serial);
            else if (w[0] == "mute") _conference.MuteAll();
            else if (w[0] == "clear") _conference.ClearRequests();
            else if (w[0] == "vol" && isNumber) _conference.SetVolume(number);
            else if (w[0] == "rec" && w.Length == 2) _conference.SetRecording(on);
            else if (w[0] == "meeting" && w.Length == 2 && on) _conference.StartMeeting();
            else if (w[0] == "meeting" && w.Length == 2) _conference.StopMeeting();
            else if (w[0] == "units" && w.Length == 2 && !on) _conference.TurnOffUnits();
            else if (w[0] == "status")
                CrestronConsole.ConsoleCommandResponse(
                    "En ligne : {0}, places : {1}, micros : [{2}], demandes : [{3}], volume : {4} dB, reunion : {5}, enregistrement : {6}, postes : {7}, batterie min : {8} %, erreur : {9}",
                    _conference.IsOnline, _conference.Seats.Count,
                    string.Join(",", _conference.Speakers.Select(n => n.ToString()).ToArray()),
                    string.Join(",", _conference.Requests.Select(n => n.ToString()).ToArray()),
                    _conference.VolumeDb, _conference.IsMeetingOpen, _conference.IsRecording,
                    _conference.OnlineUnits, _conference.LowestBattery, _conference.LastError);
            else CrestronConsole.ConsoleCommandResponse(Help);
        }
    }
}
