using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using NpgsqlTypes;
using VRCX.Common.Utils;

namespace VRCX.Common.VrcxDb;

public static class NpgsqlEnumExtensions
{
    private readonly record struct PgEnumInfo(
        Action<NpgsqlDbContextOptionsBuilder> Map,
        Action<NpgsqlDataSourceBuilder> MapDataSource,
        Action<ModelBuilder> Register);

    private static PgEnumInfo BuildInfo<TEnum>() where TEnum : struct, Enum
    {
        var type = typeof(TEnum);
        var attr = type.GetCustomAttribute<PgEnumAttribute>()
            ?? throw new InvalidOperationException($"{type.Name} is missing [PgEnum]");

        var pgTypeName = attr.Name;

        var members = type
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => f.GetCustomAttribute<PgNameAttribute>()?.PgName)
            .Where(n => n is not null)
            .Cast<string>()
            .ToArray();

        return new PgEnumInfo(
            Map: b => b.MapEnum<TEnum>(pgTypeName, attr.Schema),
            MapDataSource: b => b.MapEnum<TEnum>(attr.Schema is null ? pgTypeName : $"{attr.Schema}.{pgTypeName}"),
            Register: m => m.HasPostgresEnum(attr.Schema, pgTypeName, members));
    }

    private static readonly PgEnumInfo[] Enums =
    [
        BuildInfo<UserState>(),
        BuildInfo<PresenceKind>(),
        BuildInfo<VisitSource>(),
        BuildInfo<FavoriteType>(),
        BuildInfo<InstanceAccessType>(),
    ];

    public static NpgsqlDbContextOptionsBuilder MapPgEnums(this NpgsqlDbContextOptionsBuilder builder)
    {
        foreach (var info in Enums)
            info.Map(builder);
        return builder;
    }

    /// <summary>
    /// The same enums on a data source built here. EF maps them itself only on a data source it
    /// builds, and one handed to it has to come with them.
    /// </summary>
    public static NpgsqlDataSourceBuilder MapPgEnums(this NpgsqlDataSourceBuilder builder)
    {
        foreach (var info in Enums)
            info.MapDataSource(builder);
        return builder;
    }

    public static ModelBuilder RegisterPgEnums(this ModelBuilder modelBuilder)
    {
        foreach (var info in Enums)
            info.Register(modelBuilder);
        return modelBuilder;
    }
}
