// Enables C# records / init-only setters when targeting .NET Framework 4.8.
// (This compiler-required type is in-box on .NET 5+, but not on .NET Framework.)
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}
