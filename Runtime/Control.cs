namespace Kelpie.Runtime;

public enum Surface { Browser, Desktop }
public sealed record ControlAction(Surface Surface, string Target, string Operation);
public interface IControlExecutor
{
    Task<string> ExecuteAsync(ControlAction action, CancellationToken token);
}

public static class Control
{
    // The trusted host fixes the target, executor and action, including VM selection.
    public static ReadGrant Bind(IControlExecutor executor, ControlAction action, bool observation = false)
        => new(token => executor.ExecuteAsync(action, token), Mutates: !observation,
            MandatoryConfirmation: !observation)
        { OutputOrigin = action.Surface == Surface.Browser ? "browser" : "desktop" };
}
