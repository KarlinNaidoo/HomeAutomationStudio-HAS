extern alias sandbox;
using sandbox::HomeAutomation.Sandbox.World;

namespace HomeAutomation.Tests.Sandbox;

public class PhysicsTests
{
    private static (HouseEnvironment Env, WorldConfig World) House()
    {
        var world = DefaultWorld.Create();
        world.People = 0;
        var env = new HouseEnvironment(2, new Random(1));
        env.SyncRooms(world.Rooms);
        return (env, world);
    }

    [Fact]
    public void Geyser_element_heats_150_litres_at_about_one_degree_per_3_5_minutes_and_thermostat_cuts_out()
    {
        var (env, world) = House();
        world.Speed = 1;
        var g = new GeyserState { WaterTemp = 40, RelayOn = true };
        env.Geysers["g"] = g;
        env.SimNow = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.FromHours(2)); // no showers at noon
        for (var i = 0; i < 210; i++) env.Step(1, world, DateTimeOffset.UtcNow);
        Assert.InRange(g.WaterTemp, 40.8, 41.2);
        world.Speed = 60;
        for (var i = 0; i < 2000 && g.ThermostatClosed; i++) env.Step(1, world, DateTimeOffset.UtcNow);
        Assert.False(g.Heating);
        Assert.InRange(g.WaterTemp, 59.5, 61);
    }

    [Fact]
    public void Shower_draws_hot_water_and_steams_up_the_bathroom()
    {
        var (env, world) = House();
        var g = new GeyserState { WaterTemp = 60 };
        env.Shower(g, world.Rooms);
        Assert.InRange(g.WaterTemp, 46, 50);
        Assert.Equal(30, env.Room("bathroom").HumidityBoost);
    }

    [Fact]
    public void Rooms_follow_the_day_and_outdoors_swings_more_than_indoors()
    {
        var (env, world) = House();
        world.Speed = 3600;
        env.SimNow = new DateTimeOffset(2026, 12, 18, 3, 0, 0, TimeSpan.FromHours(2));
        double minOut = 99, maxOut = -99, minIn = 99, maxIn = -99;
        for (var i = 0; i < 48 * 4; i++)
        {
            env.Step(0.25, world, DateTimeOffset.UtcNow);
            var o = env.Room("garden").Temperature;
            var l = env.Room("lounge").Temperature;
            if (i > 96) { minOut = Math.Min(minOut, o); maxOut = Math.Max(maxOut, o); minIn = Math.Min(minIn, l); maxIn = Math.Max(maxIn, l); }
        }
        Assert.True(maxOut - minOut > 10, $"outdoor swing {maxOut - minOut}");
        Assert.True(maxIn - minIn < maxOut - minOut, "insulated rooms swing less");
        Assert.True(env.Room("garden").Lux >= 0);
    }

    [Fact]
    public void Walking_into_a_room_trips_motion_there()
    {
        var (env, world) = House();
        world.People = 1;
        env.SyncPeople(1, world.Rooms);
        var now = DateTimeOffset.UtcNow;
        env.WalkInto("kitchen", now);
        Assert.Equal(now, env.Room("kitchen").LastMotion);
        Assert.Equal("kitchen", env.People[0].RoomId);
    }
}
