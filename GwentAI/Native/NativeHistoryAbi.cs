using System.Runtime.InteropServices;

namespace GwentAI.Native
{
    // ABI 8 public creation history; hidden templates are zero unless public or remembered.
    [StructLayout(LayoutKind.Sequential)]
    public struct GwCreationTrace
    {
        public int Step, Card, Spawner, Creator, Template, FromHidden, ToHidden;
    }
}
