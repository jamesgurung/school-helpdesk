using System.Reflection;

namespace SchoolHelpdesk.Tests.Infrastructure;

internal static class StaticField
{
  public static void Set(Type type, string name, object value)
  {
    var field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)
      ?? throw new MissingFieldException(type.FullName, name);
    field.SetValue(null, value);
  }
}
