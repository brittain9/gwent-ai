"""Shared client paths and card-pool parsing for the local scripts."""

import os
from pathlib import Path
import re
import zipfile

ROOT = Path(__file__).resolve().parents[1]
CLIENT = Path(os.environ.get('GWENT_CLIENT', ROOT.parent / 'client')).resolve()
DEFINITIONS = CLIENT / 'Gwent_Data' / 'StreamingAssets' / 'data_definitions'
HOST_CORE = Path(os.environ.get('GWENT_HOST_CORE', ROOT / 'dist' / 'host-core' / 'GwentHost.Core.dll'))

# From Templates.xml: collectible cards and leaders in the base set.
BASE_SET = 1
BRONZE = 1
TEMPLATE = re.compile(
    r'<Template\s+Id="(\d+)"[^>]*?DebugName="([^"]*)"[^>]*?Availability="(\d+)"[^>]*?FactionId="(\d+)"[^>]*?Tier="(\d+)"'
)
FACTIONS = {
    1: 'Neutral',
    2: 'Monsters',
    4: 'Nilfgaard',
    8: 'NorthernRealms',
    16: 'Scoiatael',
    32: 'Skellige',
}
STOCK_PERSONALITY = {
    'Monsters': 'p_Monsters_Practice_Easy',
    'Nilfgaard': 'p_Nilfgaard_Practice',
    'NorthernRealms': 'p_NorthernRealms_Practice',
    'Scoiatael': "p_Scoia'tael_Practice_Easy",
    'Skellige': 'p_Skellige_Practice',
}


def card_pool():
    """Collectible cards and leaders of the user's client: {id: (name, faction, tier)},
    named as players see them (the English localization; the template's
    debug name when it has none)."""
    with zipfile.ZipFile(DEFINITIONS) as archive:
        text = archive.read("Templates.xml").decode("utf-8-sig")
        names = dict(re.findall(r'^"cards";"(\d+)_name";"(.*)"\r?$',
                                archive.read("Localization/en_us.csv").decode("utf-8-sig"), re.M))
    return {
        int(m[1]): (names.get(m[1], m[2]), int(m[4]), int(m[5]))
        for m in TEMPLATE.finditer(text)
        if int(m[3]) == BASE_SET
    }


def host_command(host=HOST_CORE):
    """The command line that runs the .NET 10 headless host, before its own arguments."""
    return ['dotnet', str(host), '--client', str(CLIENT)]
