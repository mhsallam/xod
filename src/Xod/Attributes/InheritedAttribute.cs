using System;

namespace Xod
{
    /// <summary>Does nothing (ISS-156): a derived type stores the properties it inherits, and XOD's attributes on a base
    /// class's virtual property apply to an override (ISS-122).</summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
    [Obsolete("[Inherited] does nothing: a derived type stores the properties it inherits, and XOD's attributes on a base class's virtual property apply to an override. It will be removed.")]
    public class InheritedAttribute : Attribute
    {
    }
}
