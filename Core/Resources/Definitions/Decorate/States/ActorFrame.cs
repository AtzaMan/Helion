namespace Helion.Resources.Definitions.Decorate.States;

public class ActorFrame
{
    public readonly string Sprite;
    public readonly int Frame;
    public readonly int Ticks;
    public readonly int RandomTicksMin;
    public readonly int RandomTicksMax;
    public readonly bool KeepSprite;
    public readonly bool KeepFrame;
    public readonly ActorFrameProperties Properties;
    public readonly ActorActionFunction? ActionFunction;
    public ActorFlowControl? FlowControl;

    public ActorFrame(string sprite, int frame, int ticks, ActorFrameProperties properties,
        ActorActionFunction? actionFunction, int randomTicksMin = -1, int randomTicksMax = -1,
        bool keepSprite = false, bool keepFrame = false)
    {
        Sprite = sprite;
        Frame = frame;
        Ticks = ticks;
        RandomTicksMin = randomTicksMin;
        RandomTicksMax = randomTicksMax;
        KeepSprite = keepSprite;
        KeepFrame = keepFrame;
        Properties = properties;
        ActionFunction = actionFunction;
    }

    public override string ToString() => $"{Sprite} {Frame} {Ticks} action={ActionFunction} flow={FlowControl}]";
}
