# StatFixes

Server mod for Puck build B1494. It corrects two things the game counts wrongly, at the point where the game records a stat. The game's own table, the in-game scoreboard and everything that reads the table then agree, and nothing has to be overwritten afterwards.

Neither rule uses a timer. Both look at the state of the game at the moment of the event.

Runs on a dedicated server only. In a game client it does nothing.

## The rules

### 1. Hits: only when the target was standing

The game adds a hit for every tackle event. Before a tackle it checks the player who hits (speed, force, off the ice, balanced, not slipped or fallen) but not the player who is hit. Two things follow:

- One knock-down fires two tackle events and counts two hits.
- A tackle on a player who is already down counts again.

With the rule, a hit is counted only when the target was standing before the contact. It is not counted when the target was already slipped or fallen at the start of the physics tick, or when the same target already gave a counted hit in the same physics tick.

### 2. Deflected shots: the puck's path after the deflection decides

When a defending skater touches a shot, the game books a blocked shot as soon as any other player touches the puck. If that player is the goalie stopping a puck that was still going in, the skater gets a block and the goalie gets nothing: no save, and no shot on goal for the shooter.

With the rule, the puck's path at the moment it leaves the defender decides, using the game's own prediction (`Puck.PredictTrajectory` and `PuckReleaseClassifier.IsOnTarget`):

| Puck's path when it leaves the defender | Result |
|---|---|
| Still heading into the net | No block. The shot stays alive. A goalie stop is a shot on goal for the shooter and a save for the goalie, confirmed the way the game confirms every save. A goal is a goal. |
| No longer heading into the net | The blocked shot, as the game counts it. |

## For the game's developers

Both issues reproduce on a stock B1494 dedicated server. The mod is a workaround; the changes below would fix them at the source.

### Hits

Steps: phase Play, two skaters on opposite teams. A jumps and hits B, who is standing still, at about 9.5 m/s. A's `hits` goes up by 2, and the server log shows `[MatchStatistics] Hit by A on B` followed by `Repeated 1 more times within 1 s`. Measured: 9 of 9 tackles, both `PlayerBodyTackled` events in the same physics tick.

Cause: `PlayerBody.OnCollisionEnter` checks the player who hits, not the player who is hit, and runs twice for one knock-down. The second run finds the target already slipped by the first and fires the tackle again.

Proposed change: require the target to be up in the tackle condition.

```csharp
if (speed >= tackleSpeedThreshold && force >= tackleForceThreshold
    && !IsGrounded && IsBalanced && !HasSlipped && !HasFallen
    && !component.HasSlipped && !component.HasFallen)      // new: the target must be up
{
    component.Slip();
    EventManager.Trigger(new PlayerBodyTackled(this, component));
}
```

### Deflected shots

Steps: phase Play, a shooter, a defender of the other team standing between the shooter and the net, that team's goalie in the butterfly. Shoot on net so the puck clips the defender and carries on to the goalie. Recorded: one shot attempt for the shooter, one blocked shot for the defender, no shot on goal and no save. Measured: 4 of 4 such shots; in one of them the puck left the defender at 23 m/s toward the net, 4.4 m from the goal line.

Cause: in `ShotTracker` an opposing player's touch on a shot in flight becomes a pending stop, and a pending stop is confirmed as soon as a different player touches the puck. When that player is the goalie, his touch confirms the skater's block, and his own stop is not counted because the shot is no longer in flight.

Proposed change: decide when the deflecting contact ends, from the puck's path at that moment.

```
on a touch by an opposing SKATER while the shot is in flight:
    remember him as the deflector; do not set Stopper yet

on the release of that contact (PuckReleased gives position and velocity):
    if PuckReleaseClassifier.IsOnTarget(shooter.Team, puck.PredictTrajectory(position, velocity))
        keep the shot in flight          // a goalie touch is then the usual pending save
    else
        Stopper = the deflector          // blocked shot, confirmed as today
```

The release always arrives before the next touch, because a new contact flushes the pending one first.

## Settings

Optional file `stat_fixes.txt` in the server folder, read once at start. `1` is on, `0` is off. Without the file both rules are on.

```
hit_rule=1
deflection_rule=1
```

## Build and install

```
dotnet build -c Release -p:PuckDir=<folder of a B1494 server or game install>
```

Copy `bin\Release\net48\StatFixes.dll` to `<server>\Plugins\StatFixes\B1494\StatFixes.dll` and restart the server. The log shows one line at start:

```
[StatFixes] Enabled. Hit rule ON, deflection rule ON.
```

Every count it leaves out or adds is logged with a `[StatFixes]` line.

## How it was checked

Scripted bot drills on a stock B1494 dedicated server:

| Drill | Without the mod | With the mod |
|---|---|---|
| 5 jump tackles on a standing opponent | 10 tackle events, 10 hits | 10 tackle events, 5 hits |
| Shots at a defender standing in the path, the puck clips him and the goalie stops it | 4 such shots: 4 blocks, 0 saves, 0 shots on goal | 6 such shots: 0 blocks, 6 saves, 6 shots on goal |
| Shots the defender stops by himself | counted as blocks | counted as blocks (33 of 33) |
| Shots that reach the goalie untouched | attempt, shot on goal, save | the same (46 of 46) |

Not checked yet: real players, a deflection that then goes into the net, a separate later tackle on a player who is still down.

## Good to know

- The game sends its stat table to the game's backend at the end of a match. Counts corrected by this mod are part of what is sent.
- The rules hook public methods of the game (`MatchStatistics.RecordHit`, `RecordBlockedShot`, `RecordShotAttempt`, `PuckStatistics.HandleTouch`, `HandleGoal`, `EndPlay`) and listen to the public `PuckReleased` event. A game update that renames them stops the mod from loading its patches; the game then counts as it does without the mod.
