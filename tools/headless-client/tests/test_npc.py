"""`/npc`: an NPC comes into space beside a pilot, locks the pilot's ship and shoots it (eve.rs only: the reference's NPCs are driven by its own AI).

    EVE_LIVE_SLOW=1 EVE_LIVE_HOST=host:port [EVE_LIVE_SERVER=eve.rs] pytest tests/test_npc.py

One character undocks, binds and waits out its undocking protection (an NPC cannot hurt a ship that is protected), then says `/npc 1 Blood Visionary`: a
rat of the authored profile of that name, armed with the laser its hull carries (`dotnet/src/Eve.Npc`, `oracle/fixtures/npc/hull_weapons.json`), running the
simulation's `belt rat` behavior tree (deviation 46). The pilot is told of the ball coming into space, of the NPC's locking it, of its shots (`OnSpecialFX`) and of the damage they do
(`OnDamageMessage`) and its ship's shield takes the damage. It needs the simulation, so it is skipped against a server without one.
"""

from __future__ import annotations

import os
import re
import uuid

import pytest

from evecli import packet

from tests import dbseed
from tests import test_login_to_character as base
from tests.test_belt_rats import NPC_FIRST
from tests.test_death import DEATH, _names
from tests.test_module import CAPACITOR, changes_of
from tests.test_others import hold_still, watch
from tests.test_target import plain_race, unbatched
from tests.test_weapon import shots_of, slims_in
from tests.test_undock import STATION, SYSTEM, actions_of, arrive, args_of, number

pytestmark = [
    pytest.mark.skipif(not base.LIVE, reason="set EVE_LIVE_HOST=host:port to test against a running server"),
    pytest.mark.skipif(os.environ.get("EVE_LIVE_SLOW") != "1", reason="a minute: set EVE_LIVE_SLOW=1"),
    pytest.mark.skipif(os.environ.get("EVE_LIVE_SERVER", "eve.rs") == "reference", reason="the reference's NPCs are its own"),
]

def _target_update_is(event: dict, what: str, item: int) -> bool:
    if event["name"] != "OnTarget":
        return False
    args = args_of(event)["$tuple"]
    return len(args) > 1 and args[0] == what and number(args[1]) == item

def _expanded(event: dict) -> tuple[set, str]:
    """The names of a Destiny update's actions and their text, with a `PackagedAction` opened as the client opens it (the ball of a rat that
    comes into space beside a ship in motion is packaged)."""
    try:
        actions, _ = actions_of(event)
    except (KeyError, TypeError, ValueError):
        return _names(event), str(event)
    return {name for _, name, _ in actions}, str(actions)


def _actions(event: dict) -> list:
    try:
        return actions_of(event)[0]
    except (KeyError, TypeError, ValueError):
        return []


def leave_station(who, ballpark) -> None:
    """The pilot flies on out of the station's sphere before a rat is called: the undock point lies inside the sphere (a ship leaving its station
    is not bumped by it, a rat is), so a rat that orbits a ship still inside it is held off at the sphere's surface, out of its weapon's reach."""
    radius = float(dbseed.sql(f"select doc->>'radius' from sde.types where key = "
                              f"(select doc->>'typeID' from sde.\"npcStations\" where key = '{STATION}')") or 0)
    who.call_bound(ballpark, "CmdSetSpeedFraction", 1.0)
    # the Cockroach flies at up to 1 km/s: out of the sphere and 15 km past it
    watch({"events": who}, min(150.0, (radius + 15_000.0) / 800.0))


def _fraction(value) -> float:
    """A layer of a damage state: the shield's is `(fraction, tau, time)`, the armor's and the hull's a number."""
    if isinstance(value, dict) and "$tuple" in value:
        value = value["$tuple"][0]
    return float(value)


def _hurt_state(event: dict, ship_id: int) -> bool:
    """A destiny update that tells the ship's damage state with a layer below full."""
    if event["name"] != "DoDestinyUpdate":
        return False
    for _, name, args in _actions(event):
        if name != "OnDamageStateChange" or number(args["$tuple"][0]) != ship_id:
            continue
        layers = args["$tuple"][1]["$tuple"]
        if any(_fraction(layer) < 1.0 for layer in layers[:3]):
            return True
    return False


def hurt(event) -> bool:
    """A damage message of another's weapon that did damage (a miss is told with a damage of 0)."""
    if event["name"] != "OnDamageMessage" or "otherPlayerWeapons" not in str(event):
        return False
    return re.search(r"\['damage', 0(\.0)?\]", str(event)) is None


def test_a_spawned_rat_locks_the_pilot_and_shoots_it():
    race = plain_race(DEATH["races"][0], "victim")
    run = uuid.uuid4().hex[:10]
    with base.connect(f"walk-npc-{run}") as who:
        _, ship_id, _, _ = arrive(who, race, run)
        dbseed.set_hull(ship_id, dbseed.COCKROACH)
        service = who.call("ship", "MachoBindObject", (STATION, 15), None)
        who.call_bound(service[0], "Undock", ship_id, False)
        ballpark = who.call("beyonce", "MachoBindObject", SYSTEM, None)
        watch({"events": who}, 3.0)
        who.call("dogmaIM", "MachoBindObject", (SYSTEM, 5), None)
        watch({"events": who}, 45.0, until=lambda seen: any(e["name"] == "OnInvulnCancelled" for e in seen["events"]))
        leave_station(who, ballpark[0])
        hold_still(who, ballpark[0])

        reply = who.call("slash", "SlashCmd", "/npc 1 Blood Visionary")
        text = getattr(reply, "value", reply)
        text = text.decode() if isinstance(text, bytes) else str(text)
        assert text.startswith("Spawned 1 hull from Blood Visionary: 1x Blood Visionary."), text

        # a shot that misses is told as a damage message of 0 and changes no damage state: the walk waits for a shot that hurts
        seen = unbatched(watch({"events": who}, 120.0, until=lambda s: any(hurt(e) for e in unbatched(s["events"])))["events"])
        # the damage state of the hit comes with the destiny update after the damage message
        seen += unbatched(watch({"events": who}, 3.0)["events"])
        # the rat is the ball of an NPC (the simulation's NPC ids start at NPC_FIRST); other item rows (the ship's modules) carry slims too
        rat = next((item for item, _ in slims_in(seen) if item >= NPC_FIRST), 0)
        assert rat, f"the rat did not come into space: {[event['name'] for event in seen]}"
        flow = seen
        spawn_index = next(
            (i for i, event in enumerate(flow)
             if event["name"] == "DoDestinyUpdate" and "AddBalls2" in _expanded(event)[0] and str(rat) in _expanded(event)[1]),
            None,
        )
        assert spawn_index is not None, [(event["name"], sorted(_names(event)) if event["name"] == "DoDestinyUpdate" else None) for event in flow]
        lock_index = next(
            i for i, event in enumerate(flow)
            if _target_update_is(event, "otheradd", rat)
        )
        # the rat's laser seen running. The reference tells a shot's damage message first and the laser's effect with the next destiny update
        # (loot.json, the rat's first laser hit: OnDamageMessage, then OnSpecialFX effects.Laser with the damage state); eve.rs sends both in
        # the same tick and the client gets them in either order, so the walk asks only that both come after the lock
        fx_index = next(
            i for i, event in enumerate(flow)
            if event["name"] == "DoDestinyUpdate" and "OnSpecialFX" in _names(event) and str(rat) in str(event) and "effects.Laser" in str(event)
        )
        first_shot = next(i for i, event in enumerate(flow) if event["name"] == "OnDamageMessage" and "otherPlayerWeapons" in str(event))
        incoming_index = next((i for i, event in enumerate(flow) if hurt(event)), None)
        if incoming_index is None:
            # every shot missed: what the shots were, what the rat was told to do and the figures the chance to hit is made of
            kind = next((k for item, k in slims_in(flow) if item == rat), 0)
            figures = {}
            for type_id in (kind, dbseed.COCKROACH):
                try:
                    figures[type_id] = dbseed.sql("select elem->>'attributeID', elem->>'value' from sde.\"typeDogma\", "
                                                  "jsonb_array_elements(doc->'dogmaAttributes') elem where key::text = "
                                                  f"'{int(type_id)}' and elem->>'attributeID' in ('37', '54', '158', '160', '552', '620', '508', '51')").split()
                except Exception as failure:  # the figures only explain the failure
                    figures[type_id] = f"not read: {failure}"
            shots = [re.findall(r"'(hitQuality|damage)', (\d+(?:\.\d+)?)", str(e)) for e in flow if e["name"] == "OnDamageMessage"]
            # where the two ships were and how they moved: the chance to hit is made of their distance and of how fast the rat crosses the ship's sight
            moves = [str(action)[:200] for e in flow if e["name"] == "DoDestinyUpdate"
                     for action in _actions(e)
                     if action[1] in ("SetBallPosition", "SetBallVelocity", "Orbit", "Stop", "SetSpeedFraction")
                     and any(str(i) in str(action) for i in (rat, ship_id))]
            pytest.fail(f"no shot of the rat hurt the ship in 120 s; rat {rat} type {kind}; ship {ship_id}; figures {figures}; "
                        f"{len(shots)} shots {shots[:6]}; moves {moves[:12]} ... {moves[-12:]}")
        assert spawn_index < lock_index < min(first_shot, fx_index), [event["name"] for event in flow]
        assert first_shot <= incoming_index, [event["name"] for event in flow]
        # the ship's damage state is told with the hit, showing the ship the worse for it. The reference tells the damage message first and the damage
        # state with the next destiny update (loot.json, the rat's first laser hit); eve.rs sends both in the same tick and the client gets them in
        # either order, so the walk asks for a damage state after the lock that shows the hit
        damage_state_index = next((i for i, event in enumerate(flow) if i > lock_index and _hurt_state(event, ship_id)), None)
        assert damage_state_index is not None, (
            "the client's ship damage state did not show the rat's hit; after the lock the client was told "
            f"{[(e['name'], sorted(_names(e)) if e['name'] == 'DoDestinyUpdate' else None) for e in flow[lock_index:]]}; "
            f"the hit was {str(flow[incoming_index])[:600]}")
        names = [e["name"] for e in seen]
        actions = set().union(*(_expanded(e)[0] for e in seen if e["name"] == "DoDestinyUpdate"))
        # the ball comes into space, the rat orbits the pilot, locks it and shoots it
        assert "AddBalls2" in actions, sorted(actions)
        assert "Orbit" in actions, sorted(actions)
        assert "OnTarget" in names, sorted(set(names))
        assert "OnDamageMessage" in names, sorted(set(names))

def test_a_pilot_who_shoots_a_rat_dead_is_told_of_its_bounty():
    """The pilot locks the smallest armed rat there is (15 points of hull in all: `Petty Thief`) and fires its gun until the rat is gone: the rat's ball is
    taken out of space and the pilot is told what it will be paid (`OnBountyAddedToPayout`)."""
    race = plain_race(DEATH["races"][0], "victim")
    run = uuid.uuid4().hex[:10]
    with base.connect(f"walk-npc-kill-{run}") as who:
        _, ship_id, modules, _ = arrive(who, race, run)
        dbseed.set_hull(ship_id, dbseed.COCKROACH)
        gun = modules[1]
        service = who.call("ship", "MachoBindObject", (STATION, 15), None)
        who.call_bound(service[0], "Undock", ship_id, False)
        ballpark = who.call("beyonce", "MachoBindObject", SYSTEM, None)
        watch({"events": who}, 3.0)
        dogma = who.call("dogmaIM", "MachoBindObject", (SYSTEM, 5), None)
        watch({"events": who}, 45.0, until=lambda seen: any(e["name"] == "OnInvulnCancelled" for e in seen["events"]))
        hold_still(who, ballpark[0])

        reply = who.call("slash", "SlashCmd", "/npc 1 Petty Thief")
        text = getattr(reply, "value", reply)
        text = text.decode() if isinstance(text, bytes) else str(text)
        assert text.startswith("Spawned 1 hull from Petty Thief"), text
        arrived = watch({"events": who}, 6.0)["events"]
        rats = [int(item) for event in arrived for item, _ in re.findall(r'\["itemID", \{"\$long": (\d+)\}\], \["typeID", (\d+)\]', str(event).replace("'", '"')) if int(item) != ship_id]
        assert rats, "the rat did not come into space"
        rat = rats[0]

        who.call_bound(dogma[0], "AddTarget", rat)
        locked = watch({"events": who}, 20.0, until=lambda seen: rat in [t if not isinstance(t, dict) else t["$long"] for t in map(lambda x: getattr(x, "value", x), who.call_bound(dogma[0], "GetTargets"))])["events"]
        assert any(
            _target_update_is(event, "add", rat)
            for event in unbatched(locked)
        ), "the client did not receive the pilot's completed target lock"
        # a rat circles its target at ten kilometres (the client's own default for a fighting NPC) and the gun reaches seven: the pilot goes to the rat
        who.call_bound(ballpark[0], "CmdOrbit", rat, 2000)
        watch({"events": who}, 8.0)
        who.call_bound(dogma[0], "Activate", gun, "targetAttack", rat, 1000)
        def payout_and_ball_removal(seen: dict[str, list[dict]]) -> bool:
            events = seen["events"]
            has_payout = any(event["name"] == "OnBountyAddedToPayout" for event in events)
            has_removal = any(
                "RemoveBalls" in _names(event)
                for event in events
                if event["name"] == "DoDestinyUpdate"
            )
            return has_payout and has_removal

        seen = watch({"events": who}, 120.0, until=payout_and_ball_removal)["events"]
        names = [e["name"] for e in seen]
        counts = {n: names.count(n) for n in set(names)}
        hits = [str(shot.get("damage")) for shot in shots_of(seen)]
        assert hits, "the client did not receive a player weapon damage message"
        assert "OnBountyAddedToPayout" in names, (counts, hits[:12], sorted(set().union(*(_names(e) for e in seen if e["name"] == "DoDestinyUpdate"))))
        actions = set().union(*(_expanded(e)[0] for e in seen if e["name"] == "DoDestinyUpdate"))
        assert "RemoveBalls" in actions, sorted(actions)
        activation_index = next(
            i for i, event in enumerate(seen)
            if event["name"] == "OnGodmaShipEffect" and number(args_of(event)["$tuple"][0]) == gun and args_of(event)["$tuple"][3]
        )
        shot_index = next(
            i for i, event in enumerate(seen)
            if event["name"] == "OnDamageMessage"
            and {key: value for key, value in args_of(event)["$tuple"][0]["$dict"]}.get("attackType") == "me"
        )
        removal_index = next(
            i for i, event in enumerate(seen)
            if event["name"] == "DoDestinyUpdate" and "RemoveBalls" in _names(event)
        )
        assert activation_index < shot_index < removal_index, [event["name"] for event in seen]
        capacitor_updates = [
            (i, item, new, old)
            for i, event in enumerate(seen) if event["name"] == "OnModuleAttributeChanges"
            for item, attribute, new, old in changes_of(event)
            if i > activation_index and number(item) == ship_id and attribute == CAPACITOR and new != old
        ]
        capacitor_updates = [update for update in capacitor_updates if update[0] > activation_index]
        assert capacitor_updates, "the client did not receive the pilot ship's capacitor changes after its gun activated"
        assert (
            activation_index < shot_index < capacitor_updates[0][0] < removal_index
        ), [event["name"] for event in seen]

        # the wreck the host made comes into space where the rat was (a little after the bounty: it is an item first), the pilot opens it, and what it holds is what its slim item says
        # it holds (`isEmpty`); what a table gives is a draw, so what is in it is not said here (the unit tests roll known numbers)
        wrecks = [item for event in seen for item, _ in slims_in([event]) if item not in (ship_id, rat)]
        if not wrecks:
            late = watch({"events": who}, 6.0)["events"]
            seen.extend(late)
            wrecks = [item for event in late for item, _ in slims_in([event]) if item not in (ship_id, rat)]
        assert wrecks, "the wreck of the rat did not come into space"
        wreck = wrecks[0]
        bounty_index = next(i for i, event in enumerate(seen) if event["name"] == "OnBountyAddedToPayout")
        wreck_index = next(i for i, event in enumerate(seen) if any(item == wreck for item, _ in slims_in([event])))
        assert removal_index < wreck_index, [event["name"] for event in seen]
        # the pilot is where the fight was: it goes to the wreck, and may open it within two and a half kilometres of its surface (`TargetTooFar` before that)
        who.call_bound(ballpark[0], "CmdOrbit", wreck, 500)
        opened = None
        for _ in range(12):
            watch({"events": who}, 2.5)
            try:
                opened = who.call("invbroker", "MachoBindObject", (SYSTEM, 5), ("GetInventoryFromId", (wreck, 0), None))[1]
                break
            except packet.MachoError as error:
                continue
        assert opened is not None, "the pilot could not open the wreck of the rat after going to it"
        rows = [row.fields() for row in who.call_bound(opened, "List")]
        assert all(int(row["locationID"]) == wreck for row in rows), rows
        shown_empty = re.search(r'\["isEmpty", (True|False|true|false|1|0)\]', str([e for e in seen if wreck in [i for i, _ in slims_in([e])]]).replace("'", '"'))
        assert shown_empty is not None, "the client did not receive the wreck's isEmpty state"
        assert (shown_empty.group(1).lower() in ("true", "1")) == (not rows), (shown_empty.group(1), rows)

def test_a_rat_that_launches_missiles_shows_the_pilot_each_missile_and_the_missiles_hurt_it():
    """A hull with `missileLaunchingForEntity` (the Guristas Invader: Scourge Rockets) launches missiles of its own: the pilot is shown each as a ball with a launch, and
    the damage of one that lands is told at the hit quality of a missile (`oracle/fixtures/npc/hull_weapons.json`: the launcher is what the reference makes of the hull)."""
    race = plain_race(DEATH["races"][0], "victim")
    run = uuid.uuid4().hex[:10]
    with base.connect(f"walk-npc-missile-{run}") as who:
        _, ship_id, _, _ = arrive(who, race, run)
        dbseed.set_hull(ship_id, dbseed.COCKROACH)
        service = who.call("ship", "MachoBindObject", (STATION, 15), None)
        who.call_bound(service[0], "Undock", ship_id, False)
        ballpark = who.call("beyonce", "MachoBindObject", SYSTEM, None)
        watch({"events": who}, 3.0)
        who.call("dogmaIM", "MachoBindObject", (SYSTEM, 5), None)
        watch({"events": who}, 45.0, until=lambda seen: any(e["name"] == "OnInvulnCancelled" for e in seen["events"]))
        hold_still(who, ballpark[0])

        reply = who.call("slash", "SlashCmd", "/npc 1 Guristas Invader still")
        text = getattr(reply, "value", reply)
        text = text.decode() if isinstance(text, bytes) else str(text)
        assert text.startswith("Spawned 1 hull from Guristas Invader"), text
        arrived = watch({"events": who}, 6.0)["events"]
        rats = [int(item) for event in arrived for item, _ in re.findall(r'\["itemID", \{"\$long": (\d+)\}\], \["typeID", (\d+)\]', str(event).replace("'", '"')) if int(item) != ship_id]
        assert rats, "the rat did not come into space"
        # the rat attacks what comes within 4,750 m of it and comes out 5 km off: the pilot goes to it
        who.call_bound(ballpark[0], "CmdOrbit", rats[0], 2000)

        seen = watch({"events": who}, 90.0, until=lambda s: any(e["name"] == "OnDamageMessage" for e in s["events"]))["events"]
        actions = [name for e in seen if e["name"] == "DoDestinyUpdate" for name in _names(e)]
        hits = shots_of_others(seen)
        assert "LaunchMissile" in actions, (text[:500], sorted(set(actions)), sorted({e["name"] for e in seen}), hits[:2])
        assert "AddBalls2" in actions, sorted(set(actions))
        assert hits, "no missile landed"
        assert {h["hitQuality"] for h in hits} == {3}, hits

def shots_of_others(events: list) -> list:
    """The combat-log messages of attacks on the pilot (`attackType` `otherPlayerWeapons`), as `{key: value}`."""
    from tests.test_undock import args_of

    out = []
    for event in events:
        if event["name"] == "OnDamageMessage":
            message = {k: v for k, v in args_of(event)["$tuple"][0]["$dict"]}
            if message.get("attackType") == "otherPlayerWeapons":
                out.append(message)
    return out
