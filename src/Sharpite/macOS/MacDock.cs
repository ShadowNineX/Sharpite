namespace Sharpite;

internal static class MacDock
{
    internal static bool SetActions(int window, (string Id, string Title)[] actions) =>
        Native.sp_extra(window, Feature.AppActions, 0,
            string.Join('\n', actions.Select(action => $"{action.Id}\t{action.Title}"))) != 0;
}
