using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;
using Dorc.ApiModel;
using Dorc.PersistentData.Model;

namespace Dorc.PersistentData.EntityTypeConfigurations
{
    public class ServerEntityTypeConfiguration : IEntityTypeConfiguration<Server>
    {
        public void Configure(EntityTypeBuilder<Server> builder)
        {
            builder
                .ToTable("Server", "deploy")
                .HasKey(k => k.Id);

            builder
                .Property(e => e.Name)
                .HasMaxLength(32);

            builder
                .Property(e => e.OsName)
                .HasMaxLength(50);

            builder
                .Property(e => e.Tags)
                .HasMaxLength(TagLimits.MaxTagStringLength);

            builder
                .Property(e => e.LastChecked)
                .HasColumnName("LastChecked")
                .HasConversion(
                    v => v,
                    v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : (DateTime?)null);

            builder
                .Property(e => e.IsReachable)
                .HasColumnName("IsReachable");

            builder
                .Property(e => e.UnreachableSince)
                .HasColumnName("UnreachableSince")
                .HasConversion(
                    v => v,
                    v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : (DateTime?)null);

            builder
                .HasMany(s => s.Daemons)
                .WithMany(d => d.Server)
                .UsingEntity(
                    j => j.HasOne(typeof(Daemon))
                        .WithMany()
                        .HasForeignKey("DaemonId"),
                    j => j.HasOne(typeof(Server))
                        .WithMany()
                        .HasForeignKey("ServerId"),
                    configureJoinEntityType => configureJoinEntityType
                        .ToTable("ServerDaemon", schema: "deploy")
                        .HasKey("ServerId", "DaemonId"));

            builder
                .HasMany(s => s.Environments)
                .WithMany(e => e.Servers)
                .UsingEntity(
                    j => j.HasOne(typeof(Model.Environment))
                        .WithMany()
                        .HasForeignKey("EnvId"),
                    j => j.HasOne(typeof(Server))
                        .WithMany()
                        .HasForeignKey("ServerId"),
                    configureJoinEntityType => configureJoinEntityType
                        .ToTable("EnvironmentServer", schema: "deploy"));
        }
    }
}
