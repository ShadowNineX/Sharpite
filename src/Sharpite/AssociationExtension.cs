using System.Text.RegularExpressions;

namespace Sharpite;

internal static class AssociationExtension
{
    internal static bool IsValid(string extension) =>
        Regex.IsMatch(extension, @"\A[A-Za-z0-9][A-Za-z0-9-]{0,62}\z", RegexOptions.NonBacktracking);
}
