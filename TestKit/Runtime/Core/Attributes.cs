using System;
namespace SharpOS.TestKit;

[AttributeUsage((AttributeTargets)0x0040)]
internal sealed class FactAttribute : Attribute { public string? Skip { get; set; } public int Timeout { get; set; } }

[AttributeUsage((AttributeTargets)0x0040)]
internal sealed class TheoryAttribute : Attribute { public string? Skip { get; set; } public int Timeout { get; set; } }

[AttributeUsage((AttributeTargets)0x0040, AllowMultiple = true)]
internal sealed class InlineDataAttribute : Attribute { public InlineDataAttribute(params object?[] data) { } }

/// <summary>A test body that is re-run with the Nth allocation failing, N = 0, 1, 2, ... until nothing is injected.</summary>
[AttributeUsage((AttributeTargets)0x0040)]
internal sealed class OomSweepAttribute : Attribute { public bool Persistent { get; set; } public int Timeout { get; set; } }

[AttributeUsage((AttributeTargets)0x0040, AllowMultiple = true)]
internal sealed class TraitAttribute : Attribute { public TraitAttribute(string name, string value) { } }

[AttributeUsage((AttributeTargets)0x0040)] internal sealed class NoLeakCheckAttribute : Attribute { }
[AttributeUsage((AttributeTargets)0x0040)] internal sealed class CpusAttribute : Attribute { public int Min { get; set; } }
[AttributeUsage((AttributeTargets)0x0040)] internal sealed class RequiresDeviceAttribute : Attribute { public uint ClassCode { get; set; } }
/// <summary>User target only: the test passes iff its process is killed (e.g. by a fault).</summary>
[AttributeUsage((AttributeTargets)0x0040)] internal sealed class ExpectKillAttribute : Attribute { }
