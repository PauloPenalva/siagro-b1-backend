using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace SiagroB1.Application.Tests.Support;

/// <summary>SqlException não tem construtor público: monta por reflexão, com o número e o texto do erro.</summary>
public static class SqlExceptions
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static SqlException Create(int number, string message = "")
    {
        var error = (SqlError)RuntimeHelpers.GetUninitializedObject(typeof(SqlError));
        Field(typeof(SqlError), "_number", "<Number>k__BackingField").SetValue(error, number);
        Field(typeof(SqlError), "_message", "<Message>k__BackingField").SetValue(error, message);
        var errors = (SqlErrorCollection)RuntimeHelpers.GetUninitializedObject(typeof(SqlErrorCollection));
        Field(typeof(SqlErrorCollection), "_errors").SetValue(errors, new List<object> { error });
        var exception = (SqlException)RuntimeHelpers.GetUninitializedObject(typeof(SqlException));
        Field(typeof(SqlException), "_errors").SetValue(exception, errors);
        Field(typeof(Exception), "_message").SetValue(exception, message);
        return exception;
    }

    private static FieldInfo Field(Type type, params string[] names) =>
        names.Select(n => type.GetField(n, Flags)).First(f => f is not null)!;
}
