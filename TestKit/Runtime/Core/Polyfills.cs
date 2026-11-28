using System;
namespace System.Runtime.CompilerServices
{
    // The compiler matches these by name. If your corlib already defines them you only get a CS0436 warning.
    internal sealed class CallerArgumentExpressionAttribute : Attribute
    {
        public CallerArgumentExpressionAttribute(string parameterName) { ParameterName = parameterName; }
        public string ParameterName { get; }
    }
    internal sealed class CallerLineNumberAttribute : Attribute { }
    internal sealed class CallerFilePathAttribute : Attribute { }
}

namespace System
{
    internal sealed class ParamArrayAttribute : Attribute { }
}
