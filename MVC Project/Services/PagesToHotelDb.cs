#nullable enable

using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Orapmshms.Services;

/// <summary>
/// The connection this module opens, found by NAME at run time.
///
/// Naming a SqlClient package at compile time is what CS1069 is:
///
///     "The type name 'SqlConnection' could not be found in the namespace
///      'System.Data.SqlClient'. This type has been forwarded to assembly
///      'System.Data.SqlClient' - consider adding a reference to that
///      assembly."
///
/// On .NET 8 both System.Data.SqlClient and Microsoft.Data.SqlClient are NuGet
/// packages, and a module may not add one. Whichever the project references,
/// the class is called SqlConnection and derives from
/// System.Data.Common.DbConnection - so it is bound by name here, and
/// everything after that is DbConnection / DbCommand / DbParameter, which are
/// in the framework itself.
///
/// A static helper class, because the master registers everything public in
/// Services/ by convention and chokes on a class it cannot construct.
/// </summary>
internal static class PagesToHotelDb
{
    private const int CommandTimeoutSeconds = 60;

    private static readonly object Gate = new();
    private static Type? _connectionType;
    private static bool _probed;

    /// <summary>The project's own SqlConnection, opened by the caller.</summary>
    internal static DbConnection Connection(string connectionString)
    {
        Probe();

        if (_connectionType == null)
        {
            throw new InvalidOperationException(
                "No SqlConnection type was found in this application. " +
                "Add a reference to Microsoft.Data.SqlClient or System.Data.SqlClient.");
        }

        object? instance = Activator.CreateInstance(_connectionType, connectionString);

        return instance as DbConnection
               ?? throw new InvalidOperationException(
                      "The SqlConnection type found is not a DbConnection.");
    }

    private static void Probe()
    {
        if (_probed && _connectionType != null) return;

        lock (Gate)
        {
            if (_probed && _connectionType != null) return;

            // Ask for the usual packages by name first: an assembly that has
            // not been touched yet is not in GetAssemblies().
            foreach (string name in new[] { "Microsoft.Data.SqlClient", "System.Data.SqlClient" })
            {
                try
                {
                    Type? type = Assembly
                        .Load(new AssemblyName(name))
                        .GetType(name + ".SqlConnection");

                    if (type != null)
                    {
                        _connectionType = type;
                        break;
                    }
                }
                catch
                {
                    // not referenced under that name; try the next one
                }
            }

            if (_connectionType == null)
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.IsDynamic) continue;

                    try
                    {
                        Type? type = assembly.GetTypes().FirstOrDefault(t =>
                            string.Equals(t.Name, "SqlConnection", StringComparison.Ordinal) &&
                            typeof(DbConnection).IsAssignableFrom(t));

                        if (type != null)
                        {
                            _connectionType = type;
                            break;
                        }
                    }
                    catch
                    {
                        // a single unloadable assembly must not stop the probe
                    }
                }
            }

            // Latch only on success, so a later load is still picked up rather
            // than the module giving up until the app pool recycles.
            _probed = _connectionType != null;
        }
    }

    // ------------------------------------------------------------ commands

    internal static DbCommand Command(
        DbConnection connection, string sql, DbTransaction? transaction = null)
    {
        DbCommand command = connection.CreateCommand();

        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = CommandTimeoutSeconds;

        if (transaction != null) command.Transaction = transaction;

        return command;
    }

    /// <summary>
    /// A typed, sized text parameter. DbType.String is NVARCHAR, which is what
    /// the page's AddWithValue sent - under an ANSI type an action name holding
    /// a non-ASCII character would be coerced and would quietly stop matching
    /// the duplicate check.
    ///
    /// The size matters as much as the type: AddWithValue inferred it from the
    /// value, so every different length produced a different query plan.
    /// </summary>
    internal static void AddText(DbCommand command, string name, int size, string? value)
    {
        DbParameter parameter = command.CreateParameter();

        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        if (size > 0) parameter.Size = size;
        parameter.Value = value ?? string.Empty;

        command.Parameters.Add(parameter);
    }

    internal static void AddInt(DbCommand command, string name, int value)
    {
        DbParameter parameter = command.CreateParameter();

        parameter.ParameterName = name;
        parameter.DbType = DbType.Int32;
        parameter.Value = value;

        command.Parameters.Add(parameter);
    }

    // -------------------------------------------------------------- reading

    internal static string Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? string.Empty
            : (Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty);

    /// <summary>
    /// support. Declared as an int, but this column has been seen as a bit
    /// and as a '1'/'0' string on older installations, so all three are read.
    /// The page did int.TryParse and compared the result to 1.
    /// </summary>
    internal static bool Flag(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return false;

        object value = reader.GetValue(ordinal);

        if (value is bool b) return b;

        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

        return text.Trim() is "1" or "True" or "true" or "TRUE" or "Y" or "y";
    }

    /// <summary>
    /// An int, or 0. NEVER throws: these columns are nvarchar on some
    /// installations, and one row holding '' or 'Y' used to take the whole
    /// page down with a FormatException that surfaced as "could not be
    /// loaded" and nothing else.
    /// </summary>
    internal static int ToInt(object? value)
    {
        if (value == null || value == DBNull.Value) return 0;

        if (value is int i) return i;
        if (value is bool b) return b ? 1 : 0;

        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? n
            : 0;
    }
}
