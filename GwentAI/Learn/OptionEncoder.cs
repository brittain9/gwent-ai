using GwentGameplay;

namespace GwentAI.Learn
{
    // Shared enum-to-integer codes for the neural encoder (V2Encoder).
    public static class OptionEncoder
    {
        public static int Location(ELocation location)
        {
            switch (location)
            {
                case ELocation.Melee: return 1;
                case ELocation.Ranged: return 2;
                case ELocation.Siege: return 3;
                case ELocation.Hand: return 4;
                case ELocation.Deck: return 5;
                case ELocation.Graveyard: return 6;
                default: return location == 0 ? 0 : 7;
            }
        }

        public static int RequestKind(ARequestAction request)
        {
            switch (request.GetRequestType())
            {
                case ERequestType.PlayCard: return 0;
                case ERequestType.Mulligan: return 1;
                case ERequestType.TargetCards: return 2;
                case ERequestType.TargetLocations: return 3;
                case ERequestType.Choice: return 4;
                default: return 0;
            }
        }
    }
}
