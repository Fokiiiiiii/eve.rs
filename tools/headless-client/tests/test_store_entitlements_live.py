"""The New Eden Store against a running server: what the client is told it can buy, and what a refused purchase leaves alone.

    EVE_LIVE_HOST=host:port pytest tests/test_store_entitlements_live.py

A new account enters a new character. The in-game store's PLEX offers (Omega and MCT) are offered for checkout, since the host
settles PLEX purchases in that store (PersistenceNewEdenStoreRuntime.StorePurchases; the settlement itself is covered by
NewEdenStoreHostTests). The cash PLEX offer has no payment provider and stays closed, and its refused purchase changes no wallet,
subscription, training queue or session notification. Skipped unless EVE_LIVE_HOST is set.
"""

import os
import uuid

import pytest

from evecli import marshal as m
from evecli.observe import notifications_of

from tests.test_login_to_character import WALK, connect, revive

LIVE = os.environ.get("EVE_LIVE_HOST", "")
pytestmark = pytest.mark.skipif(not LIVE, reason="set EVE_LIVE_HOST=host:port to test against a running server")

def enter_new_character(client, run: str) -> int:
    creation = next(step for step in WALK["steps"] if step["call"][1] == "CreateCharacterWithDoll" and "ok" in step)
    service, method, described = creation["call"]
    character_id = m.plain(client.call(service, method, *[revive(value, run) for value in described]))
    client.notifications.clear()
    client.call("charUnboundMgr", "SelectCharacterID", charID=character_id, secondChoiceID=None, skipTutorial=False)
    return character_id

def plex_balance(client) -> int:
    return m.plain(client.call("vaultManager", "get_account_balance", "PLX"))

def names(client) -> set:
    return {event["name"] for event in notifications_of(client)}

def test_plex_offers_are_open_and_a_cash_purchase_fails_closed_without_a_payment_provider():
    run = uuid.uuid4().hex[:10]
    with connect(f"store-{run}") as client:
        enter_new_character(client, run)
        balance = plex_balance(client)
        subscription = m.plain(client.call("subscriptionMgr", "GetSubscriptionTime"))
        clone_grade = m.plain(client.call("subscriptionMgr", "GetCloneGrade"))
        training = m.plain(client.call("userSvc", "GetUpdatedMultiCharacterTraining", False))
        client.notifications.clear()

        for offer_id in ("omega_30_days", "mct_slot_30_days"):
            availability = m.plain(client.call("storeManager", "can_purchase_offer", offer_id))
            assert availability["canPurchase"] is True, (offer_id, availability)
            assert availability["purchaseLimitedReason"] is None, (offer_id, availability)
            assert availability["storeOfferID"] == offer_id, (offer_id, availability)

        availability = m.plain(client.call("storeManager", "can_purchase_offer", "cash_plex_100_usd", store_id=9))
        assert availability["canPurchase"] is False
        assert availability["purchaseLimitedReason"] == "payment_unavailable"
        assert availability["offerID"] is None
        assert availability["storeOfferID"] is None
        purchase = client.call("storeManager", "buy_offer", "cash_plex_100_usd", "USD", 1, store_id=9)
        assert m.plain(purchase) is None, "the cash offer returned success without a payment provider"

        assert plex_balance(client) == balance
        assert m.plain(client.call("subscriptionMgr", "GetSubscriptionTime")) == subscription
        assert m.plain(client.call("subscriptionMgr", "GetCloneGrade")) == clone_grade
        assert m.plain(client.call("userSvc", "GetUpdatedMultiCharacterTraining", False)) == training
        assert names(client) == set()
