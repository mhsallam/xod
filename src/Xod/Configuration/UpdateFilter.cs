namespace Xod
{
    public class UpdateFilter
    {
        public string[] Properties { get; set; }
        public UpdateFilterBehavior Behavior { get; set; }
    }

    /// <summary>Does nothing (ISS-156): no method takes it.</summary>
    [System.Obsolete("LazyLoadFilter does nothing: no method takes it. It will be removed.")]
    public class LazyLoadFilter
    {
        public string[] Properties { get; set; }
    }

    public enum UpdateFilterBehavior
    {
        Target,
        Skip
    }

    /// <summary>Does nothing (ISS-156): no method takes or returns it.</summary>
    [System.Obsolete("ReservedPropertyType does nothing: no method takes or returns it. It will be removed.")]
    public enum ReservedPropertyType
    {
        Primary,
        Unique,
        None
    }
}
