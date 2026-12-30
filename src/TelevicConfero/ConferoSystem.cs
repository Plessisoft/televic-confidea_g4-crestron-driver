using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace TelevicConfero
{
    public enum SeatRole { Delegate, Vip, Chairperson, Listener }

    public enum MicrophoneMode { DirectSpeak, Request, Group, Operator, HandsFree }

    /// <summary>
    /// Systeme Confidea G4. Les changements arrivent par notification ;
    /// aucune methode de commande ne bloque l'appelant.
    /// </summary>
    public sealed class ConferoSystem : IDisposable
    {
        private const string Modules = "Discussion,Meeting,Recording,Audio,Device,Room";
        private const int NotificationTimeout = 60000;
        private const int RetryDelay = 5000;

        private readonly ConferoApi _api;
        private readonly Action<string> _log;
        private readonly object _lock = new object();
        private readonly Queue<Action> _commands = new Queue<Action>();
        private readonly SortedDictionary<int, Seat> _seats = new SortedDictionary<int, Seat>();
        private readonly SortedDictionary<string, Unit> _units = new SortedDictionary<string, Unit>();
        private Dictionary<string, int> _seatOfUnit = new Dictionary<string, int>();
        private readonly HashSet<string> _lowUnits = new HashSet<string>();
        private readonly ManualResetEvent _stopped = new ManualResetEvent(false);
        private volatile HttpWebRequest _waiting;
        private bool _started;

        public bool IsOnline { get; private set; }
        public bool IsRecording { get; private set; }
        public bool IsMeetingOpen { get; private set; }
        public string MeetingTitle { get; private set; }

        /// <summary>Volume des haut-parleurs des postes, en dB.</summary>
        public double VolumeDb { get; private set; }

        /// <summary>Volume maximal accepte par SetVolume.</summary>
        public double MaxVolumeDb { get; set; }

        public MicrophoneMode Mode { get; private set; }
        public int MaxSpeakers { get; private set; }
        /// <summary>Postes sans fil en ligne, sans compter le WAP.</summary>
        public int OnlineUnits { get; private set; }

        /// <summary>Charge du poste le plus faible en %, -1 si inconnue.</summary>
        public int LowestBattery { get; private set; }

        /// <summary>Seuil de BatteryLow, en %.</summary>
        public int LowBatteryThreshold { get; set; }

        /// <summary>Version de Confero, null si le WAP ne la donne pas.</summary>
        public string SoftwareVersion { get; private set; }

        public string LastError { get; private set; }

        /// <summary>Places qui parlent ou demandent la parole, dans l'ordre.</summary>
        public IList<int> Speakers { get; private set; }
        public IList<int> Requests { get; private set; }

        public IList<Seat> Seats
        {
            get { lock (_lock) return _seats.Values.Select(seat => seat.Copy()).ToList(); }
        }

        public IList<Unit> Units
        {
            get { lock (_lock) return _units.Values.Select(unit => unit.Copy()).ToList(); }
        }

        /// <summary>Un etat a change. Appele depuis un thread de la bibliotheque.</summary>
        public event Action StateChanged;

        /// <summary>Une place a change : micro ou demande de parole. Utile pour orienter une camera.</summary>
        public event Action<Seat> SeatChanged;

        /// <summary>Un poste vient de passer sous LowBatteryThreshold. Signale une fois par decharge.</summary>
        public event Action<Unit> BatteryLow;

        public ConferoSystem(ConferoApi api, Action<string> log = null)
        {
            _api = api;
            _log = log ?? (_ => { });
            Speakers = new int[0];
            Requests = new int[0];
            LowestBattery = -1;
            LowBatteryThreshold = 20;
        }

        public void Start()
        {
            if (_started) return;
            _started = true;
            new Thread(Listen) { IsBackground = true, Name = "ConferoEvents" }.Start();
            new Thread(RunCommands) { IsBackground = true, Name = "ConferoCommands" }.Start();
        }

        public void Dispose()
        {
            _stopped.Set();
            HttpWebRequest waiting = _waiting;
            if (waiting != null) waiting.Abort();
            lock (_lock) Monitor.PulseAll(_lock);
        }

        // --- Commandes -------------------------------------------------------

        /// <summary>Ouvre ou ferme un micro. Efface aussi sa demande de parole.</summary>
        public void SetMicrophone(int seat, bool on)
        {
            Command("micro " + seat, "PUT", "discussion/seats/" + seat,
                new { microphoneOn = on, requestingToSpeak = false });
        }

        public void ToggleMicrophone(int seat)
        {
            bool on;
            lock (_lock)
            {
                Seat known;
                on = _seats.TryGetValue(seat, out known) && known.MicrophoneOn;
            }
            SetMicrophone(seat, !on);
        }

        /// <summary>Ferme tous les micros, president compris.</summary>
        public void MuteAll() { Command("couper tous les micros", "DELETE", "discussion/speakers"); }

        /// <summary>Ferme les micros des delegues seulement.</summary>
        public void MuteDelegates() { Command("couper les delegues", "DELETE", "discussion/speakers/delegates"); }

        /// <summary>
        /// Change le role d'une place. Il s'applique a la place, pas a la personne :
        /// verifier que la reunion en cours l'accepte.
        /// </summary>
        public void SetRole(int seat, SeatRole role)
        {
            string path = "room/seats/" + seat, name = role.ToString().ToLowerInvariant();
            Enqueue("role de la place " + seat, () =>
            {
                // La specification montre un objet dans ses exemples mais une chaine dans son schema
                try { _api.Send("PATCH", path, new { role = name }); }
                catch (ConferoException error)
                {
                    if (error.StatusCode != 400) throw;
                    _api.Send("PATCH", path, name);
                }
            });
        }

        public void ClearRequests() { Command("effacer les demandes", "DELETE", "discussion/requests"); }

        /// <summary>Change le mode micro et le nombre de micros ouverts, sans toucher aux autres options.</summary>
        public void SetDiscussion(MicrophoneMode mode, int maxSpeakers)
        {
            if (maxSpeakers < 1 || maxSpeakers > 8)
                throw new ArgumentOutOfRangeException("maxSpeakers", "attendu : 1 a 8");
            Enqueue("mode de discussion", () =>
            {
                var settings = (JObject)_api.Send("GET", "discussion/settings");
                settings["microphoneMode"] = ToApi(mode);
                settings["maximumNumberOfSpeakers"] = maxSpeakers;
                _api.Send("PUT", "discussion/settings", settings);
            });
        }

        /// <summary>Volume des haut-parleurs des postes, en dB. Limite par MaxVolumeDb.</summary>
        public void SetVolume(double db)
        {
            var gain = (int)Math.Round(Math.Min(db, MaxVolumeDb) * 10);      // unite de l'API : 0,1 dB
            Command("volume", "PUT", "audio/loudspeakervolume", new { gain });
        }

        public void SetRecording(bool on)
        {
            Command("enregistrement", "PUT", "recording/state", new { state = on ? "recording" : "idle" });
        }

        /// <summary>Ouvre une reunion a partir du modele local.</summary>
        public void StartMeeting()
        {
            Command("ouverture de reunion", "POST", "meeting", new { kind = "NewMeetingFromLocalTemplate" });
        }

        public void StopMeeting() { Command("fermeture de reunion", "DELETE", "meeting"); }

        /// <summary>Eteint tous les postes sans fil. Ils se rallument a la main.</summary>
        public void TurnOffUnits()
        {
            Command("extinction des postes", "POST", "device/devices/actions", new { action = "turnOff" });
        }

        public void Reboot() { Command("redemarrage", "POST", "system/reboot"); }

        private void Command(string name, string method, string path, object body = null)
        {
            Enqueue(name, () => _api.Send(method, path, body));
        }

        private void Enqueue(string name, Action action)
        {
            lock (_lock)
            {
                if (!IsOnline)
                {
                    LastError = name + " : systeme hors ligne";
                    _log(LastError);
                    return;       // rejouer plus tard un ordre de micro surprendrait
                }
                _commands.Enqueue(() =>
                {
                    try { action(); }
                    catch (ConferoException error) { Report(name + " : " + error.Message); }
                    catch (IOException error) { Report(name + " : " + error.Message); }
                });
                Monitor.PulseAll(_lock);
            }
        }

        private void RunCommands()
        {
            while (!_stopped.WaitOne(0))
            {
                Action command;
                lock (_lock)
                {
                    if (_commands.Count == 0)
                    {
                        Monitor.Wait(_lock, 1000);
                        continue;
                    }
                    command = _commands.Dequeue();
                }
                command();
            }
        }

        // --- Notifications ---------------------------------------------------

        private void Listen()
        {
            long nextId = 0;
            while (!_stopped.WaitOne(0))
            {
                try
                {
                    if (!IsOnline)
                    {
                        nextId = 0;
                        LoadAll();
                        IsOnline = true;
                        LastError = null;
                        _log("en ligne");
                        Notify();
                    }
                    string path = "notification/events?include-filter=" + Modules
                        + (nextId > 0 ? "&minimum-id=" + nextId : "");
                    JToken message = _api.Send("GET", path, null, NotificationTimeout, request =>
                    {
                        _waiting = request;
                        if (_stopped.WaitOne(0)) request.Abort();
                    });
                    if (message == null) continue;         // 204 : rien de neuf, on se remet a l'ecoute

                    bool first = nextId == 0;
                    nextId = (long)message["id"] + 1;
                    // Un changement a pu passer entre LoadAll et la premiere ecoute
                    if (first || (bool?)message["discontinuity"] == true) LoadAll();
                    else Apply((string)message["module"], (string)message["name"], message["data"]);
                    Notify();
                }
                catch (Exception error)
                {
                    if (_stopped.WaitOne(0)) break;
                    if (!(error is IOException || error is ConferoException || error is InvalidCastException
                          || error is ArgumentException || error is FormatException)) throw;
                    Offline(error.Message);
                    _stopped.WaitOne(RetryDelay);
                }
            }
        }

        private void Offline(string reason)
        {
            bool changed = IsOnline || LastError != reason;
            lock (_lock)
            {
                IsOnline = false;
                _commands.Clear();
            }
            if (changed) Report("hors ligne : " + reason);
            LastError = reason;
        }

        private void LoadAll()
        {
            JToken seats = _api.Send("GET", "discussion/seats");
            var changed = new List<Seat>();
            lock (_lock)
            {
                var before = new Dictionary<int, Seat>(_seats);
                _seats.Clear();
                foreach (JToken item in seats)
                {
                    Seat seat = ToSeat(item), old;
                    _seats[seat.Number] = seat;
                    if (!before.TryGetValue(seat.Number, out old) || Differs(old, seat)) changed.Add(seat.Copy());
                }
            }
            Speakers = ToList(_api.Send("GET", "discussion/speakers"));
            Requests = ToList(_api.Send("GET", "discussion/requests"));
            ApplySettings(_api.Send("GET", "discussion/settings"));
            foreach (Seat seat in changed) RaiseSeat(seat);

            // Fonctions selon licence ou configuration : leur absence n'est pas une panne
            Optional(() => IsRecording = (string)_api.Send("GET", "recording/state")["state"] == "recording");
            Optional(() => VolumeDb = (int)_api.Send("GET", "audio/loudspeakervolume")["gain"] / 10.0);
            LoadMeeting();
            LoadDevices();
        }

        private void LoadMeeting()
        {
            IsMeetingOpen = false;
            MeetingTitle = null;
            Optional(() =>
            {
                JToken meeting = _api.Send("GET", "meeting");
                IsMeetingOpen = meeting != null;
                if (meeting is JObject) MeetingTitle = (string)meeting["title"];
            });
        }

        private void LoadDevices()
        {
            Optional(() =>
            {
                var seats = new Dictionary<string, int>();
                foreach (JToken seat in _api.Send("GET", "room/seats/discussion"))
                    foreach (JToken serial in seat["units"] ?? new JArray())
                        seats[(string)serial] = (int)seat["seatNumber"];
                lock (_lock) _seatOfUnit = seats;
            });
            Optional(() =>
            {
                JToken devices = _api.Send("GET", "device/devices");
                lock (_lock) _units.Clear();
                foreach (JToken device in devices) ApplyDevice(device);
            });
            UnitsChanged();
        }

        private void ApplyDevice(JToken device)
        {
            var type = (string)device["deviceType"];
            if (type == "confideaWapG4") SoftwareVersion = (string)device["softwareVersion"];
            if (type != "confideaG4Flex" && type != "confideaG4Go") return;

            JToken power = device["powerState"], battery = power == null ? null : power["batteryStatus"];
            var unit = new Unit
            {
                Serial = (string)device["serial"],
                IsOnline = (string)device["state"] == "online",
                OnExternalPower = power != null && (string)power["powerSource"] != "battery",
                Firmware = (string)device["firmwareVersion"],
                SlotA = Level(battery, "slotA"),
                SlotB = Level(battery, "slotB"),
                MinutesLeft = battery == null ? -1 : (int?)battery["runtimeToEmpty"] ?? -1
            };
            unit.Battery = Math.Max(unit.SlotA, unit.SlotB);
            // Certains firmwares renvoient 0 partout, meme batterie pleine : c'est une valeur inconnue
            if (unit.Battery <= 0 && unit.MinutesLeft <= 0)
                unit.Battery = unit.SlotA = unit.SlotB = unit.MinutesLeft = -1;

            int seat;
            lock (_lock)
            {
                unit.SeatNumber = _seatOfUnit.TryGetValue(unit.Serial, out seat) ? seat : 0;
                _units[unit.Serial] = unit;
            }
        }

        private static int Level(JToken battery, string slot)
        {
            JToken details = battery == null ? null : battery["details"];
            JToken found = details == null ? null : details.FirstOrDefault(item => (string)item["slotName"] == slot);
            return found == null ? -1 : (int?)found["percentage"] ?? -1;
        }

        /// <summary>Met a jour les totaux et signale les postes qui passent sous le seuil.</summary>
        private void UnitsChanged()
        {
            var low = new List<Unit>();
            lock (_lock)
            {
                List<Unit> online = _units.Values.Where(unit => unit.IsOnline).ToList();
                OnlineUnits = online.Count;
                LowestBattery = online.Where(unit => unit.Battery >= 0)
                    .Select(unit => unit.Battery).DefaultIfEmpty(-1).Min();
                foreach (Unit unit in online)
                {
                    if (unit.Battery < 0) continue;
                    if (unit.Battery < LowBatteryThreshold && !unit.OnExternalPower)
                    {
                        if (_lowUnits.Add(unit.Serial)) low.Add(unit.Copy());
                    }
                    // Marge : une charge qui oscille autour du seuil ne doit pas repeter l'alerte
                    else if (unit.OnExternalPower || unit.Battery >= LowBatteryThreshold + 5)
                        _lowUnits.Remove(unit.Serial);
                }
            }
            Action<Unit> handler = BatteryLow;
            if (handler != null)
                foreach (Unit unit in low) handler(unit);
        }

        private static void Optional(Action action)
        {
            try { action(); }
            catch (ConferoException error)
            {
                if (error.StatusCode == 401) throw;
            }
        }

        private void Apply(string module, string name, JToken data)
        {
            switch (module + "." + name)
            {
                case "Discussion.SeatChanged":
                    Seat seat = ToSeat(data);
                    lock (_lock) _seats[seat.Number] = seat;
                    RaiseSeat(seat.Copy());
                    break;
                case "Discussion.SpeakersChanged": Speakers = ToList(data); break;
                case "Discussion.RequestsChanged": Requests = ToList(data); break;
                case "Discussion.SettingsChanged": ApplySettings(data); break;
                case "Recording.StateChanged": IsRecording = (string)data["state"] == "recording"; break;
                case "Audio.LoudspeakerVolumeChanged": VolumeDb = (int)data["gain"] / 10.0; break;
                case "Meeting.MeetingStateChanged": LoadMeeting(); break;
                case "Room.SeatChanged": LoadDevices(); break;      // poste deplace vers une autre place
                case "Device.DeviceAdded":
                case "Device.DeviceChanged":
                    ApplyDevice(data);
                    UnitsChanged();
                    break;
                case "Device.DeviceRemoved":
                    lock (_lock) _units.Remove((string)data);
                    UnitsChanged();
                    break;
                case "Room.SeatAdded":
                case "Room.SeatRemoved": LoadAll(); break;
            }
        }

        private void ApplySettings(JToken data)
        {
            MicrophoneMode mode;
            if (Enum.TryParse((string)data["microphoneMode"], true, out mode)) Mode = mode;
            MaxSpeakers = (int?)data["maximumNumberOfSpeakers"] ?? MaxSpeakers;
        }

        private static Seat ToSeat(JToken data)
        {
            return new Seat
            {
                Number = (int)data["seatNumber"],
                MicrophoneOn = (bool?)data["microphoneOn"] == true,
                RequestingToSpeak = (bool?)data["requestingToSpeak"] == true,
                Role = (string)data["role"]
            };
        }

        private static bool Differs(Seat a, Seat b)
        {
            return a.MicrophoneOn != b.MicrophoneOn || a.RequestingToSpeak != b.RequestingToSpeak || a.Role != b.Role;
        }

        private static IList<int> ToList(JToken data)
        {
            return data == null ? new List<int>() : data.Select(number => (int)number).ToList();
        }

        private static string ToApi(MicrophoneMode mode)
        {
            string name = mode.ToString();
            return char.ToLowerInvariant(name[0]) + name.Substring(1);
        }

        private void Report(string message)
        {
            LastError = message;
            _log(message);
            Notify();
        }

        private void Notify()
        {
            Action handler = StateChanged;
            if (handler != null) handler();
        }

        private void RaiseSeat(Seat seat)
        {
            Action<Seat> handler = SeatChanged;
            if (handler != null) handler(seat);
        }
    }
}
