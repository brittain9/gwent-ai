"""Shared client paths and card-pool parsing for the local scripts."""

import os
from pathlib import Path
import re
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
CLIENT = Path(os.environ.get('GWENT_CLIENT', ROOT.parent / 'client')).resolve()
DEFINITIONS = CLIENT / 'Gwent_Data' / 'StreamingAssets' / 'data_definitions'
HOST_CORE = Path(os.environ.get('GWENT_HOST_CORE', ROOT / 'dist' / 'host-core' / 'GwentHost.Core.dll'))

# From Templates.xml: collectible cards and leaders in the base set.
BASE_SET = 1
BRONZE = 2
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
        templates = ET.fromstring(archive.read("Templates.xml"))
        names = dict(re.findall(r'^"cards";"(\d+)_name";"(.*)"\r?$',
                                archive.read("Localization/en_us.csv").decode("utf-8-sig"), re.M))
    return {
        int(template.attrib['Id']): (
            names.get(template.attrib['Id'], template.attrib['DebugName']),
            int(template.findtext('FactionId')),
            int(template.findtext('Tier')),
        )
        for template in templates.findall('Template')
        if int(template.attrib['Availability']) == BASE_SET
    }


def host_command(host=HOST_CORE):
    """The command line that runs the .NET 10 headless host, before its own arguments."""
    return ['dotnet', str(host), '--client', str(CLIENT)]
