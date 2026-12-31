"""Expert systems of a pilot against a running server (CH-17): the client's Consume and Remove, and the lapse of an expert system.

    EVE_LIVE_HOST=host:port EVE_PG_URL=postgres://... EVE_RUN=... tools/dev/run-eve-live.sh (or pytest tests/test_expert_system_live.py)

A new pilot docked at the start station uses an expert system item: the first one in the static data the server loads (EVE_SDE_DIR,
expertSystems.jsonl) that is neither hidden nor retired and grants a skill the pilot has not trained, so the grant is the only way that skill
shows. "Free AIR Explorer Expert System" (63826) was the fixed choice until the pinned SDE retired it; the server refuses a retired one. The list (GetMyExpertSystems) has it, the client is told the list (OnExpertSystemsUpdated), and the skill it grants is in the skills the client
reads (GetSkills), though the pilot never trained it. Remove takes it off and the skill goes. A system whose time has run out is taken off by the
expiry job. The client receives the updated list and inbox notification type 253. Skipped unless EVE_LIVE_HOST is set.
"""

import json
import os
import time
import uuid

import pytest

from evecli import marshal as m
from evecli.observe import notifications_of
from tests import dbseed
from tests.test_agents_live import new_pilot, psql, schema
from tests.test_login_to_character import connect
from tests.test_undock import STATION

LIVE = os.environ.get("EVE_LIVE_HOST", "")
pytestmark = pytest.mark.skipif(not LIVE or "EVE_SDE_DIR" not in os.environ,
                                reason="set EVE_LIVE_HOST=host:port and EVE_SDE_DIR to test against a running server")

EXPIRY_WAIT_SECONDS = 40

def activatable_expert_systems() -> list[tuple[int, list[int]]]:
    """The expert systems of the pinned SDE that the server lets a pilot use (not hidden, not retired), with the skills each grants, by type."""
    path = os.path.join(os.environ["EVE_SDE_DIR"], "expertSystems.jsonl")
    found = []
    with open(path, encoding="utf-8") as source:
        for line in source:
            row = json.loads(line)
            if row.get("hidden") or row.get("retired"):
                continue
            granted = [int(grant["typeID"]) for grant in row.get("skillsGranted", [])]
            if granted:
                found.append((int(row["_key"]), granted))
    return sorted(found)

def system_and_untrained_grant(character: int) -> tuple[int, int]:
    """An expert system the pilot may use and a skill it grants that the pilot has not trained, so that a grant is the only way it shows."""
    trained = {int(line) for line in psql(f"SELECT type_id FROM {schema('EVE_SKILLS_SCHEMA')}.character_skills WHERE character_id = {character}").split()}
    for type_id, granted in activatable_expert_systems():
        for skill in granted:
            if skill not in trained:
                return type_id, skill
    raise AssertionError("the pinned SDE has no usable expert system that grants a skill the new pilot lacks")

def contains(value, wanted: int) -> bool:
    if isinstance(value, bool):
        return False
    if isinstance(value, int):
        return value == wanted
    if isinstance(value, dict):
        return any(contains(item, wanted) for item in value.keys()) or any(contains(item, wanted) for item in value.values())
    if isinstance(value, (list, tuple)):
        return any(contains(item, wanted) for item in value)
    return False

def wait_for_notification(client, name: str, seconds: float, notice_type: int | None = None) -> bool:
    def matches(event: dict) -> bool:
        if event.get("name") != name:
            return False
        if notice_type is None:
            return True
        args = event["args"]["$tuple"][1]["$tuple"][1]["$tuple"]
        return len(args) == 5 and args[1] == notice_type

    deadline = time.monotonic() + seconds
    while True:
        if any(matches(event) for event in notifications_of(client)):
            return True
        if time.monotonic() >= deadline:
            return False
        time.sleep(0.5)

def test_an_expert_system_is_used_listed_granted_removed_and_lapses_as_the_client_sees_it():
    run = uuid.uuid4().hex[:10]
    with connect(f"expert-{run}") as client:
        character = new_pilot(client, run)
        expert, granted = system_and_untrained_grant(character)
        assert not contains(m.plain(client.call("skillHandler", "GetSkills")), granted), "the pilot has not trained the granted skill"
        assert m.plain(client.call("expertSystemMgr", "GetMyExpertSystems")) == {}

        item = dbseed.new_item(expert, owner=character, location=STATION, singleton=True)
        client.notifications.clear()
        client.call("expertSystemMgr", "ConsumeExpertSystem", item)
        assert int(psql(f"SELECT count(*) FROM {schema('EVE_INVENTORY_SCHEMA')}.items WHERE id = {item}")) == 0, "the item is used up"
        assert contains(m.plain(client.call("expertSystemMgr", "GetMyExpertSystems")), expert)
        assert contains(m.plain(client.call("skillHandler", "GetSkills")), granted), "the granted skill is in the skills the client reads"
        assert wait_for_notification(client, "OnExpertSystemsUpdated", 3.0)

        # Remove takes it off, and the skill it granted goes with it
        client.notifications.clear()
        client.call("expertSystemMgr", "RemoveMyExpertSystem", expert)
        assert m.plain(client.call("expertSystemMgr", "GetMyExpertSystems")) == {}
        assert not contains(m.plain(client.call("skillHandler", "GetSkills")), granted)
        assert wait_for_notification(client, "OnExpertSystemsUpdated", 3.0)

        # a second one lapses: its time is set to have run out, and the expiry job takes it off and tells the client
        second = dbseed.new_item(expert, owner=character, location=STATION, singleton=True)
        client.call("expertSystemMgr", "ConsumeExpertSystem", second)
        assert contains(m.plain(client.call("expertSystemMgr", "GetMyExpertSystems")), expert)
        client.notifications.clear()
        psql(f"UPDATE {schema('EVE_SKILLS_SCHEMA')}.character_expert_systems SET expires_at_ms = 0 WHERE character_id = {character}")
        assert wait_for_notification(client, "OnExpertSystemsUpdated", EXPIRY_WAIT_SECONDS)
        assert wait_for_notification(client, "OnNotificationReceived", EXPIRY_WAIT_SECONDS, notice_type=253)
        assert not any(event.get("name") == "OnExpertSystemExpired" for event in notifications_of(client))
        assert m.plain(client.call("expertSystemMgr", "GetMyExpertSystems")) == {}
        assert int(psql(f"SELECT count(*) FROM {schema('EVE_SKILLS_SCHEMA')}.character_expert_systems WHERE character_id = {character}")) == 0
