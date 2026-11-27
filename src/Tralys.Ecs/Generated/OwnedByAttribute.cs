namespace Tralys.Ecs.Generated;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
internal sealed class OwnedByAttribute : Attribute
{
    public OwnedByAttribute(params Type[] owners) { }

    public OwnedByAttribute(Type owner, params string[] members) { }
}
