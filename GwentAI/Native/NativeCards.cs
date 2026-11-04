using System;
using GwentGameplay;

namespace GwentAI.Native
{
    // Reads of a request's cards on a native state.
    public static class NativeCards
    {
        // A choice request's shown copy by its id (1000 + slot).
        public static GwChoiceCard Choice(NState state, NRequest request, EPlayerId seat, int id)
        {
            foreach (GwChoiceCard choice in state.Info(request.Id, seat).Choices)
            {
                if (choice.Id == id)
                {
                    return choice;
                }
            }
            throw new ArgumentException($"Request {request.Id} shows no choice {id}");
        }

        // OptionEncoder.SourceTemplate: the template of the card whose
        // ability asks, for targets, rows and choices; 0 otherwise.
        public static int SourceTemplate(NState state, NRequest request, EPlayerId seat)
        {
            switch (request.Type)
            {
                case ERequestType.TargetCards:
                case ERequestType.TargetLocations:
                case ERequestType.Choice:
                    return state.Info(request.Id, seat).Header.RequesterTemplate;
                default:
                    return 0;
            }
        }
    }
}
