using BackupManager.Models;

namespace BackupManager.Services;

public sealed record ServiceTypeInfo(
    ServiceType Type,
    string Name,
    string Icon,
    int DefaultPort,
    string DefaultUser,
    string Extension,
    string English,
    string Persian);

public static class ServiceTypes
{
    public static readonly IReadOnlyList<ServiceTypeInfo> All =
    [
        new(ServiceType.Postgres, "PostgreSQL", "database", 5432, "postgres", ".sql.gz",
            "All databases, roles and tablespaces with pg_dumpall",
            "همه دیتابیس‌ها، نقش‌ها و tablespaceها با pg_dumpall"),
        new(ServiceType.MySql, "MySQL", "database", 3306, "root", ".sql.gz",
            "All databases with mysqldump",
            "همه دیتابیس‌ها با mysqldump"),
        new(ServiceType.MariaDb, "MariaDB", "database", 3306, "root", ".sql.gz",
            "All databases with mariadb-dump",
            "همه دیتابیس‌ها با mariadb-dump"),
        new(ServiceType.SqlServer, "SQL Server", "database", 1433, "sa", ".tar.gz",
            "Native .bak backup of every database",
            "بکاپ .bak از همه دیتابیس‌ها"),
        new(ServiceType.Oracle, "Oracle", "database", 1521, "system", ".tar.gz",
            "Full Data Pump export",
            "خروجی کامل Data Pump"),
        new(ServiceType.MongoDb, "MongoDB", "leaf", 27017, "", ".archive.gz",
            "All databases with mongodump",
            "همه دیتابیس‌ها با mongodump"),
        new(ServiceType.Redis, "Redis", "bolt", 6379, "", ".rdb.gz",
            "RDB snapshot over the replication protocol",
            "اسنپ‌شات RDB از طریق پروتکل replication"),
        new(ServiceType.MinIO, "MinIO / S3", "bucket", 9000, "", ".tar.gz",
            "Every object of every bucket",
            "همه فایل‌های همه باکت‌ها"),
        new(ServiceType.Linux, "Linux server", "terminal", 22, "root", ".tar.gz",
            "File system snapshot over SSH",
            "اسنپ‌شات فایل‌سیستم از طریق SSH"),
    ];

    public static ServiceTypeInfo Get(ServiceType type) => All.First(t => t.Type == type);
}
