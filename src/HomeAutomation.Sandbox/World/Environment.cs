namespace HomeAutomation.Sandbox.World;

/// <summary>Live physical state of one room.</summary>
public sealed class RoomState
{
    public required string Id { get; init; }
    public double Temperature { get; set; } = 21;
    public double Humidity { get; set; } = 50;
    public double Lux { get; set; }
    public double Soil { get; set; } = 45;
    public int Occupants { get; set; }
    public DateTimeOffset LastMotion { get; set; } = DateTimeOffset.MinValue;
    public double HumidityBoost { get; set; }

    // Filled by devices every tick before the physics step.
    public double ArtificialLux { get; set; }
    public double HeatWatts { get; set; }
    public bool PumpOn { get; set; }

    /// <summary>Recent temperatures for the room chart (one sample per simulated 5 minutes).</summary>
    public Queue<double> TempHistory { get; } = new();
    public Queue<double> HumidityHistory { get; } = new();
}

/// <summary>An electric geyser (hot water cylinder) heated by a relay.</summary>
public sealed class GeyserState
{
    public double WaterTemp { get; set; } = 48;
    public double Setpoint { get; set; } = 60;
    public double Hysteresis { get; set; } = 4;
    public double Litres { get; set; } = 150;
    public double ElementWatts { get; set; } = 3000;
    /// <summary>The geyser's own thermostat closes the element circuit.</summary>
    public bool ThermostatClosed { get; set; } = true;
    public bool RelayOn { get; set; }
    public bool Heating => RelayOn && ThermostatClosed;
    public DateTimeOffset? LastShower { get; set; }
}

public sealed class Person
{
    public required string Name { get; init; }
    public string? RoomId { get; set; }
}

/// <summary>
/// The physics of the simulated house: weather, room temperatures and humidity, daylight, soil, people
/// walking around, and geysers. Runs in simulated time (Speed x real time).
/// </summary>
public sealed class HouseEnvironment
{
    private static readonly string[] Names = ["Thandi", "Sipho", "Lerato", "Pieter", "Aisha", "Johan", "Naledi", "Ravi"];
    private readonly Random _rng;
    private double _historyAccumulator;

    public HouseEnvironment(double utcOffsetHours, Random rng)
    {
        _rng = rng;
        Offset = TimeSpan.FromHours(utcOffsetHours);
        SimNow = DateTimeOffset.UtcNow.ToOffset(Offset);
    }

    public TimeSpan Offset { get; }
    public DateTimeOffset SimNow { get; set; }
    public Dictionary<string, RoomState> Rooms { get; } = new();
    public List<Person> People { get; } = [];
    public Dictionary<string, GeyserState> Geysers { get; } = new();
    public double Outdoor { get; private set; } = 20;
    public double Pressure { get; private set; } = 1013;
    public double MainsVoltage { get; private set; } = 230;
    public double Daylight { get; private set; }
    public List<string> Events { get; } = [];

    public double Hour => SimNow.TimeOfDay.TotalHours;
    public bool IsNight => Hour is >= 22.5 or < 5.5;

    public RoomState Room(string id)
    {
        if (!Rooms.TryGetValue(id, out var r)) Rooms[id] = r = new RoomState { Id = id };
        return r;
    }

    public void SyncRooms(IEnumerable<RoomConfig> rooms)
    {
        var ids = rooms.Select(r => r.Id).ToHashSet();
        foreach (var gone in Rooms.Keys.Where(k => !ids.Contains(k)).ToList()) Rooms.Remove(gone);
        foreach (var r in rooms)
        {
            if (Rooms.ContainsKey(r.Id)) continue;
            var s = Room(r.Id);
            s.Temperature = r.Outdoor ? Outdoor : 21 + _rng.NextDouble();
            s.Humidity = r.Outdoor ? 60 : 50;
        }
        foreach (var p in People.Where(p => p.RoomId is not null && !ids.Contains(p.RoomId))) p.RoomId = null;
    }

    public void SyncPeople(int count, IReadOnlyList<RoomConfig> rooms)
    {
        while (People.Count > count) People.RemoveAt(People.Count - 1);
        while (People.Count < count)
        {
            var indoor = rooms.Where(r => !r.Outdoor).ToList();
            People.Add(new Person { Name = Names[People.Count % Names.Length], RoomId = indoor.Count > 0 ? indoor[_rng.Next(indoor.Count)].Id : null });
        }
    }

    /// <summary>Someone walks into a room (from the UI). Trips its motion sensors.</summary>
    public void WalkInto(string roomId, DateTimeOffset realNow)
    {
        if (People.Count == 0) return;
        var p = People.FirstOrDefault(x => x.RoomId != roomId) ?? People[0];
        Move(p, roomId, realNow);
    }

    private void Move(Person p, string? roomId, DateTimeOffset realNow)
    {
        if (p.RoomId is { } from && Rooms.TryGetValue(from, out var fr)) fr.LastMotion = realNow;
        p.RoomId = roomId;
        if (roomId is not null && Rooms.TryGetValue(roomId, out var to)) to.LastMotion = realNow;
    }

    public void Shower(GeyserState g, IReadOnlyList<RoomConfig> rooms)
    {
        const double drawLitres = 45, coldWater = 16;
        g.WaterTemp = (g.WaterTemp * (g.Litres - drawLitres) + coldWater * drawLitres) / g.Litres;
        g.LastShower = SimNow;
        var bath = rooms.FirstOrDefault(r => r.Name.Contains("bath", StringComparison.OrdinalIgnoreCase));
        if (bath is not null) Room(bath.Id).HumidityBoost = 30;
    }

    public void Step(double realSeconds, WorldConfig world, DateTimeOffset realNow)
    {
        var simSeconds = world.Paused ? 0 : realSeconds * world.Speed;
        SimNow = SimNow.AddSeconds(simSeconds);
        var h = Hour;

        Outdoor = 18 + 8 * Math.Sin(2 * Math.PI * (h - 9) / 24);
        Daylight = Math.Max(0, Math.Sin(Math.PI * (h - 5.3) / 14.2));
        Pressure = 1013 + 4 * Math.Sin(2 * Math.PI * SimNow.DayOfYear / 3.7) + 0.6 * Math.Sin(2 * Math.PI * h / 12);
        MainsVoltage = 230 + 6 * Math.Sin(2 * Math.PI * (h - 4) / 24) - (h is >= 17 and <= 20 ? 7 : 0); // evening peak sag

        foreach (var rc in world.Rooms)
        {
            var r = Room(rc.Id);
            var eq = rc.Outdoor
                ? Outdoor
                : Outdoor + (22 - Outdoor) * rc.Insulation + r.Occupants * 0.35 + r.HeatWatts / 120 + Daylight * 1.5 * (1 - rc.Insulation);
            var tau = rc.Outdoor ? 900 : 5400;
            r.Temperature += (eq - r.Temperature) * (1 - Math.Exp(-simSeconds / tau));
            var eqH = Math.Clamp(62 - (r.Temperature - 18) * 1.6, 25, 90) + r.HumidityBoost;
            r.Humidity += (eqH - r.Humidity) * (1 - Math.Exp(-simSeconds / 1500));
            r.Humidity = Math.Clamp(r.Humidity, 5, 99);
            r.HumidityBoost *= Math.Exp(-simSeconds / 1200);
            r.Lux = Daylight * rc.WindowLux * (rc.Outdoor ? 1 : 0.9 + 0.1 * Math.Sin(SimNow.Minute)) + r.ArtificialLux;
            r.Soil += (r.PumpOn ? 2.5 / 60 : -(0.6 + 1.2 * Daylight) / 3600) * simSeconds;
            r.Soil = Math.Clamp(r.Soil, 4, 96);
        }

        _historyAccumulator += simSeconds;
        if (_historyAccumulator >= 300 || Rooms.Values.Any(r => r.TempHistory.Count == 0))
        {
            _historyAccumulator = 0;
            foreach (var r in Rooms.Values)
            {
                r.TempHistory.Enqueue(Math.Round(r.Temperature, 2));
                r.HumidityHistory.Enqueue(Math.Round(r.Humidity, 1));
                while (r.TempHistory.Count > 288) r.TempHistory.Dequeue();
                while (r.HumidityHistory.Count > 288) r.HumidityHistory.Dequeue();
            }
        }

        StepPeople(simSeconds, realSeconds, world.Rooms, realNow);
        foreach (var (id, g) in Geysers) StepGeyser(g, simSeconds, world.Rooms, id);
    }

    private void StepPeople(double simSeconds, double realSeconds, IReadOnlyList<RoomConfig> rooms, DateTimeOffset realNow)
    {
        var indoor = rooms.Where(r => !r.Outdoor).ToList();
        if (rooms.Count == 0) return;
        var night = IsNight;
        var bedroom = indoor.FirstOrDefault(r => r.Name.Contains("bed", StringComparison.OrdinalIgnoreCase));
        foreach (var p in People)
        {
            var rate = night ? 1.0 / 7200 : 1.0 / 1200;
            if (_rng.NextDouble() < 1 - Math.Exp(-rate * simSeconds))
            {
                string? target;
                if (night && bedroom is not null) target = bedroom.Id;
                else if (!night && p.RoomId is not null && Hour is > 8 and < 16 && _rng.NextDouble() < 0.1) target = null; // goes out
                else
                {
                    var pick = _rng.NextDouble() < 0.12 ? rooms : indoor;
                    target = pick.Count > 0 ? pick[_rng.Next(pick.Count)].Id : null;
                }
                if (target != p.RoomId)
                {
                    Move(p, target, realNow);
                    var name = target is null ? "left the house" : $"walked into {rooms.First(r => r.Id == target).Name}";
                    Log($"{p.Name} {name}");
                }
            }
            // Fidgeting: people in a room move now and then, which a PIR sees.
            if (p.RoomId is { } rid && Rooms.TryGetValue(rid, out var room)
                && _rng.NextDouble() < 1 - Math.Exp(-(night ? 0.01 : 0.12) * realSeconds))
                room.LastMotion = realNow;
        }
        foreach (var r in Rooms.Values) r.Occupants = People.Count(p => p.RoomId == r.Id);
    }

    private void StepGeyser(GeyserState g, double simSeconds, IReadOnlyList<RoomConfig> rooms, string deviceId)
    {
        if (g.WaterTemp >= g.Setpoint) g.ThermostatClosed = false;
        else if (g.WaterTemp <= g.Setpoint - g.Hysteresis) g.ThermostatClosed = true;
        const double ua = 2.2; // W/K standing loss of a 150 L cylinder
        var watts = g.Heating ? g.ElementWatts : 0;
        g.WaterTemp += (watts - ua * (g.WaterTemp - 22)) * simSeconds / (g.Litres * 4186);
        // Morning and evening showers.
        var h = Hour;
        var showerHour = h is >= 5.8 and <= 7.5 || h is >= 18 and <= 20.5;
        if (showerHour && People.Count > 0 && (g.LastShower is null || (SimNow - g.LastShower.Value).TotalMinutes > 25)
            && _rng.NextDouble() < 1 - Math.Exp(-simSeconds / 2400.0))
        {
            Shower(g, rooms);
            Log($"Someone showered: geyser water dropped to {g.WaterTemp:0.0} °C");
        }
    }

    private void Log(string message)
    {
        Events.Add($"{SimNow:HH:mm} {message}");
        if (Events.Count > 60) Events.RemoveAt(0);
    }
}
