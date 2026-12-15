namespace System.Runtime.CompilerServices;

/// <summary>[console] Read by the runtime (by name, on the accessing assembly): the assembly it marks may use the named
/// assembly's internal and private members. The C# console's submissions carry one per publicized assembly (the game, the
/// engine) — tools/Live/EvalCompiler.cs moves it from a marker class onto the assembly. Internal: nothing else uses it, and a
/// game defining its own keeps it.</summary>
[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
internal sealed class IgnoresAccessChecksToAttribute : Attribute
{
    public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;
    public string AssemblyName
    {
        get;
    }
}
