import json
from pathlib import Path
import plistlib
import sys


def json_equal(left, right):
    if type(left) is not type(right):
        return False
    if isinstance(left, dict):
        return left.keys() == right.keys() and all(json_equal(left[key], right[key]) for key in left)
    if isinstance(left, list):
        return len(left) == len(right) and all(json_equal(a, b) for a, b in zip(left, right))
    return left == right


def defender_payload(profile):
    if profile["PayloadType"] != "Configuration":
        raise ValueError("Expected a Configuration profile")
    payload, = (
        payload for payload in profile["PayloadContent"]
        if payload["PayloadType"] == "com.microsoft.wdav" and "deviceControl" in payload
    )
    return payload


def verify_pair(directory, name):
    data = (directory / f"{name}.mobileconfig").read_bytes()
    if not data.startswith(b"<?xml "):
        raise ValueError(f"{name}: expected an XML declaration at byte zero")
    profile = plistlib.loads(data)
    payload = defender_payload(profile)
    policy = payload["deviceControl"].pop("policy")
    if not isinstance(policy, str) or policy.encode("utf-8") != (directory / f"{name}.json").read_bytes():
        raise ValueError(f"{name}: decoded policy string differs from standalone JSON")

    switch, = (feature for feature in payload["dlp"]["features"] if feature["name"] == "DC_in_dlp")
    if switch["state"] != "enabled":
        raise ValueError(f"{name}: DC_in_dlp is not enabled")
    return profile, json.loads(policy)


def main():
    fixtures, output = map(Path, sys.argv[1:])
    _, created = verify_pair(output, "created")
    if not json_equal(created, json.loads((fixtures / "deny_removable_media_except_kingston.json").read_bytes())):
        raise ValueError("Created policy differs from the fixture")

    edited_profile, edited_policy = verify_pair(output, "edited")
    original = plistlib.loads((fixtures / "demo.mobileconfig").read_bytes(), fmt=plistlib.FMT_XML)
    original_policy = json.loads(defender_payload(original)["deviceControl"].pop("policy"))
    original_policy["rules"][0]["name"] = "Synthetic edit <&>"
    if not json_equal(edited_policy, original_policy):
        raise ValueError("Edited policy differs from the intended fixture edit")

    # Canonical binary encoding compares all remaining plist values, including their types.
    if plistlib.dumps(edited_profile, fmt=plistlib.FMT_BINARY) != plistlib.dumps(original, fmt=plistlib.FMT_BINARY):
        raise ValueError("Editing changed profile settings outside deviceControl.policy")
    print("Both decoded policy strings match standalone JSON. DC_in_dlp is enabled in both profiles.")
    print("The edited profile preserves all settings outside deviceControl.policy.")


if __name__ == "__main__":
    main()
