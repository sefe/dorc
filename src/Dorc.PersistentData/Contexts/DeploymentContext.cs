using Dorc.PersistentData.EntityTypeConfigurations;
using Dorc.PersistentData.Model;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Data;
using Audit = Dorc.PersistentData.Model.Audit;
using Database = Dorc.PersistentData.Model.Database;
using Environment = Dorc.PersistentData.Model.Environment;
using EnvironmentChainItemDto = Dorc.PersistentData.Model.EnvironmentChainItemDto;
using Property = Dorc.PersistentData.Model.Property;
using Server = Dorc.PersistentData.Model.Server;
using User = Dorc.PersistentData.Model.User;

namespace Dorc.PersistentData.Contexts
{
    public sealed class DeploymentContext : DbContext, IDeploymentContext
    {
        public const string CaseInsensitiveCollation = "SQL_Latin1_General_CP1_CI_AS";

        private readonly string nameOrConnectionString;
        private static bool _ensuredCreated = false;

        public DeploymentContext(string nameOrConnectionString)
        {
            this.nameOrConnectionString = nameOrConnectionString;
            if (!_ensuredCreated)
            {
                Database.EnsureCreated();
                _ensuredCreated = true;
            }
        }

        internal DeploymentContext(DbContextOptions<DeploymentContext> options)
            : base(options)
        {
            nameOrConnectionString = string.Empty;
        }

        public DbSet<AccessControl> AccessControls { get; set; }
        public DbSet<DeploymentDefinitionChange> DeploymentDefinitionChanges { get; set; }
        public DbSet<DeploymentDefinitionRevision> DeploymentDefinitionRevisions { get; set; }
        public DbSet<DeploymentRequestDefinition> DeploymentRequestDefinitions { get; set; }
        public DbSet<PowerShellExecutionReceipt> PowerShellExecutionReceipts { get; set; }
        public DbSet<AdGroup> AdGroups { get; set; }
        public DbSet<Audit> Audits { get; set; }
        public DbSet<AuditProperty> AuditProperties { get; set; }
        public DbSet<AuditScript> AuditScripts { get; set; }
        public DbSet<BundledRequests> BundledRequests { get; set; }
        public DbSet<Component> Components { get; set; }
        public DbSet<ConfigValue> ConfigValues { get; set; }
        public DbSet<Daemon> Daemons { get; set; }
        public DbSet<Database> Databases { get; set; }
        public DbSet<DatabaseTag> DatabaseTags { get; set; }
        public DbSet<DeploymentRequestProcess> DeploymentRequestProcesses { get; set; }
        public DbSet<DeploymentRequest> DeploymentRequests { get; set; }
        public DbSet<DeploymentResult> DeploymentResults { get; set; }
        public DbSet<TerraformPlanApproval> TerraformPlanApprovals { get; set; }
        public DbSet<TerraformDeploymentReceipt> TerraformDeploymentReceipts { get; set; }
        public DbSet<CatalogSubmission> CatalogSubmissions { get; set; }
        public DbSet<CatalogEnvironmentInputs> CatalogEnvironmentInputs { get; set; }
        public DbSet<CatalogRequestInputs> CatalogRequestInputs { get; set; }
        public DbSet<CatalogModuleUpgrade> CatalogModuleUpgrades { get; set; }
        public DbSet<TerraformDeploymentOutcome> TerraformDeploymentOutcomes { get; set; }
        public DbSet<TerraformInventoryProvenance> TerraformInventoryProvenance { get; set; }
        public DbSet<DeploymentsByProjectDate> AnalyticsDeploymentsByProjectDate { get; set; }
        public DbSet<DeploymentsByProjectMonth> AnalyticsDeploymentsByProjectMonth { get; set; }
        public DbSet<AnalyticsEnvironmentUsage> AnalyticsEnvironmentUsage { get; set; }
        public DbSet<AnalyticsUserActivity> AnalyticsUserActivity { get; set; }
        public DbSet<AnalyticsTimePattern> AnalyticsTimePattern { get; set; }
        public DbSet<AnalyticsComponentUsage> AnalyticsComponentUsage { get; set; }
        public DbSet<AnalyticsDuration> AnalyticsDuration { get; set; }
        public DbSet<AnalyticsMonthlyOutcome> AnalyticsMonthlyOutcome { get; set; }
        public DbSet<AnalyticsEnvironmentWait> AnalyticsEnvironmentWait { get; set; }
        public DbSet<AnalyticsProjectDuration> AnalyticsProjectDuration { get; set; }
        public DbSet<AnalyticsComponentReliability> AnalyticsComponentReliability { get; set; }
        public DbSet<AnalyticsRecoveryTime> AnalyticsRecoveryTime { get; set; }
        public DbSet<Environment> Environments { get; set; }
        public DbSet<EnvironmentComponentStatus> EnvironmentComponentStatuses { get; set; }
        public DbSet<EnvironmentHistory> EnvironmentHistories { get; set; }
        public DbSet<EnvironmentUser> EnvironmentUsers { get; set; }
        public DbSet<Permission> Permissions { get; set; }
        public DbSet<Project> Projects { get; set; }
        public DbSet<Property> Properties { get; set; }
        public DbSet<PropertyFilter> PropertyFilters { get; set; }
        public DbSet<PropertyValue> PropertyValues { get; set; }
        public DbSet<PropertyValueFilter> PropertyValueFilters { get; set; }
        public DbSet<RefDataAudit> RefDataAudits { get; set; }
        public DbSet<RefDataAuditAction> RefDataAuditActions { get; set; }
        public DbSet<DaemonAudit> DaemonAudits { get; set; }
        public DbSet<Container> Containers { get; set; }
        public DbSet<CloudResource> CloudResources { get; set; }
        public DbSet<ApiRegistration> ApiRegistrations { get; set; }
        public DbSet<ContainerAudit> ContainerAudits { get; set; }
        public DbSet<CloudResourceAudit> CloudResourceAudits { get; set; }
        public DbSet<ApiRegistrationAudit> ApiRegistrationAudits { get; set; }
        public DbSet<DaemonObservation> DaemonObservations { get; set; }
        public DbSet<ServerAudit> ServerAudits { get; set; }
        public DbSet<DatabaseAudit> DatabaseAudits { get; set; }
        public DbSet<RequestStatuses> RequestStatuses { get; set; }
        public DbSet<Script> Scripts { get; set; }
        public DbSet<SecureKey> SecureKeys { get; set; }
        public DbSet<Server> Servers { get; set; }
        public DbSet<ServerTag> ServerTags { get; set; }
        public DbSet<SqlPort> SqlPorts { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<DeploymentRequestAttempt> DeploymentRequestAttempts { get; set; }
        public DbSet<DeploymentResultAttempt> DeploymentResultAttempts { get; set; }

        public int RecordScriptContentHashIfUnrecorded(int scriptId, string contentHash)
        {
            if (Database.IsSqlServer())
            {
                return Database.ExecuteSqlRaw(
                    @"UPDATE [deploy].[Script]
                      SET [ContentHash] = @contentHash
                      WHERE [Id] = @scriptId
                        AND [ContentHash] IS NULL",
                    new SqlParameter("@contentHash", SqlDbType.Char, 64) { Value = contentHash },
                    new SqlParameter("@scriptId", SqlDbType.Int) { Value = scriptId });
            }

            var unrecorded = Scripts
                .Where(script => script.Id == scriptId && script.ContentHash == null)
                .AsEnumerable()
                .FirstOrDefault();
            if (unrecorded == null)
            {
                return 0;
            }

            unrecorded.ContentHash = contentHash;
            return SaveChanges();
        }

        public int RecordScriptContentHashIfUnrecorded(int scriptId, string expectedPath, string contentHash)
        {
            if (Database.IsSqlServer())
            {
                return Database.ExecuteSqlRaw(
                    @"UPDATE [deploy].[Script]
                      SET [ContentHash] = @contentHash
                      WHERE [Id] = @scriptId
                        AND [ContentHash] IS NULL
                        AND [Path] COLLATE Latin1_General_100_BIN2 = @expectedPath COLLATE Latin1_General_100_BIN2
                        AND DATALENGTH([Path]) = DATALENGTH(@expectedPath)",
                    new SqlParameter("@contentHash", SqlDbType.Char, 64) { Value = contentHash },
                    new SqlParameter("@scriptId", SqlDbType.Int) { Value = scriptId },
                    new SqlParameter("@expectedPath", SqlDbType.NVarChar, -1) { Value = expectedPath });
            }

            var unrecorded = Scripts
                .Where(script => script.Id == scriptId && script.ContentHash == null)
                .AsEnumerable()
                .FirstOrDefault(script => string.Equals(script.Path, expectedPath, StringComparison.Ordinal));
            if (unrecorded == null)
            {
                return 0;
            }

            unrecorded.ContentHash = contentHash;
            return SaveChanges();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (optionsBuilder.IsConfigured)
            {
                return;
            }

            optionsBuilder.UseSqlServer(nameOrConnectionString, sqlOptions =>
            {
                sqlOptions.CommandTimeout(60);
                sqlOptions.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(2),
                    errorNumbersToAdd: null);
            });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Dorc.ApiModel.DeploymentDefinitionHistoryApiModel>().HasNoKey()
                .ToView("DeploymentDefinitionHistoryView", "deploy");
            modelBuilder.Entity<DeploymentDefinitionChange>(entity =>
            {
                entity.ToTable("DeploymentDefinitionChange", "deploy");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ProjectName).HasMaxLength(256);
                entity.Property(x => x.Actor).HasMaxLength(256);
                entity.Property(x => x.Operation).HasMaxLength(64);
                entity.Property(x => x.SourceRecordId).HasMaxLength(128);
                entity.Property(x => x.Revision).HasMaxLength(64);
                entity.HasIndex(x => new { x.ProjectId, x.OccurredAt, x.Id });
            });
            modelBuilder.Entity<DeploymentDefinitionRevision>(entity =>
            {
                entity.ToTable("DeploymentDefinitionRevision", "deploy");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ComponentName).HasMaxLength(256);
                entity.Property(x => x.Revision).HasMaxLength(64);
                entity.HasIndex(x => new { x.ProjectId, x.ComponentId, x.Revision }).IsUnique();
            });
            modelBuilder.Entity<DeploymentRequestDefinition>(entity =>
            {
                entity.ToTable("DeploymentRequestDefinition", "deploy");
                entity.HasKey(x => new { x.DeploymentRequestId, x.Ordinal });
                entity.Property(x => x.ComponentName).HasMaxLength(256);
                entity.Property(x => x.DefinitionRevision).HasMaxLength(64);
                entity.Property(x => x.SubmittedBy).HasMaxLength(256);
                entity.HasIndex(x => new { x.ProjectId, x.SubmittedAt, x.DeploymentRequestId });
            });
            modelBuilder.Entity<PowerShellExecutionReceipt>(entity =>
            {
                entity.ToTable("PowerShellExecutionReceipt", "deploy");
                entity.HasKey(x => new { x.DeploymentResultId, x.ScriptOrdinal });
                entity.Property(x => x.DefinitionRevision).HasMaxLength(64);
                entity.Property(x => x.TextSha256).HasMaxLength(64);
                entity.Property(x => x.RuntimeVersion).HasMaxLength(64);
                entity.Property(x => x.RequestedRuntime).HasMaxLength(64);
                entity.Property(x => x.SourcePath).HasMaxLength(2048);
                entity.Property(x => x.BuildIdentity).HasMaxLength(256);
                entity.Property(x => x.Phase).HasMaxLength(32);
                entity.HasIndex(x => new { x.ProjectId, x.ObservedAt, x.DeploymentResultId });
            });
            modelBuilder.Entity<CatalogModuleUpgrade>(entity =>
            {
                entity.ToTable("CatalogModuleUpgrade", "deploy");
                entity.HasKey(x => new { x.ComponentId, x.Revision });
                entity.Property(x => x.FromVersion).HasMaxLength(64);
                entity.Property(x => x.ToVersion).HasMaxLength(64);
                entity.Property(x => x.UpdatedBy).HasMaxLength(256);
            });
            modelBuilder.Entity<TerraformDeploymentOutcome>(entity =>
            {
                entity.ToTable("TerraformDeploymentOutcome", "deploy");
                entity.HasKey(x => x.DeploymentResultId);
                entity.Property(x => x.DeploymentResultId).ValueGeneratedNever();
                entity.Property(x => x.Revision).IsConcurrencyToken();
                entity.Property(x => x.ApplyOutcome).HasMaxLength(32);
                entity.Property(x => x.InventoryOutcome).HasMaxLength(64);
                entity.Property(x => x.ArchiveOutcome).HasMaxLength(32);
                entity.Property(x => x.InventoryArtifactSha256).HasMaxLength(64).IsUnicode(false);
            });
            modelBuilder.Entity<TerraformInventoryProvenance>(entity =>
            {
                entity.ToTable("TerraformInventoryProvenance", "deploy");
                entity.HasKey(x => new { x.ComponentId, x.EnvironmentId, x.CloudResourceId });
                entity.Property(x => x.ResourceIdentifier).HasMaxLength(500);
                entity.Property(x => x.ReconciliationState).HasMaxLength(32);
            });
            modelBuilder.Entity<CatalogEnvironmentInputs>(entity =>
            {
                entity.ToTable("CatalogEnvironmentInputs", "deploy");
                entity.HasKey(x => new { x.ComponentId, x.EnvironmentId });
                entity.Property(x => x.TemplateVersion).HasMaxLength(64);
            });
            modelBuilder.Entity<CatalogRequestInputs>(entity =>
            {
                entity.ToTable("CatalogRequestInputs", "deploy");
                entity.HasKey(x => new { x.DeploymentRequestId, x.ComponentId });
                entity.Property(x => x.TemplateName).HasMaxLength(256);
                entity.Property(x => x.TemplateVersion).HasMaxLength(64);
            });
            modelBuilder.Entity<CatalogSubmission>(entity =>
            {
                entity.ToTable("CatalogSubmission", "deploy");
                entity.HasKey(x => new { x.CallerHash, x.SubmissionKey });
                entity.Property(x => x.CallerHash).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.PayloadSalt).HasMaxLength(32);
                entity.Property(x => x.PayloadFingerprint).HasMaxLength(32);
            });

            modelBuilder.Entity<TerraformDeploymentReceipt>(entity =>
            {
                entity.ToTable("TerraformDeploymentReceipt", "deploy");
                entity.Property(x => x.DefinitionRevision).HasMaxLength(64);
                entity.Property(x => x.SourceType).HasMaxLength(32);
                entity.Property(x => x.RequestedSource).HasMaxLength(2048);
                entity.Property(x => x.RequestedRef).HasMaxLength(256);
                entity.Property(x => x.SourceSubPath).HasMaxLength(1024);
                entity.Property(x => x.BuildIdentity).HasMaxLength(256);
                entity.HasKey(x => x.DeploymentResultId);
                entity.Property(x => x.DeploymentResultId).ValueGeneratedNever();
                entity.Property(x => x.ProjectName).HasMaxLength(256);
                entity.Property(x => x.EnvironmentName).HasMaxLength(256);
                entity.Property(x => x.ComponentName).HasMaxLength(256);
                entity.Property(x => x.WorkloadTarget).HasMaxLength(1024);
                entity.Property(x => x.TemplateName).HasMaxLength(256);
                entity.Property(x => x.TemplateVersion).HasMaxLength(64);
                entity.Property(x => x.GitCommitSha).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.StateStorageAccount).HasMaxLength(256);
                entity.Property(x => x.StateContainerName).HasMaxLength(256);
                entity.Property(x => x.StateKey).HasMaxLength(1024);
                entity.Property(x => x.PlanContentSha256).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.SourceSha256).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.PlanSha256).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.ExecutionPrincipalSid).HasMaxLength(256);
            });

            modelBuilder.Entity<TerraformPlanApproval>(entity =>
            {
                entity.ToTable("TerraformPlanApproval", "deploy");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ApprovedBy).HasMaxLength(256);
                entity.Property(x => x.PlanSha256).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.SourceSha256).HasMaxLength(64).IsUnicode(false);
                entity.Property(x => x.PlanContentSha256).HasMaxLength(64).IsUnicode(false);
            });

            modelBuilder.Entity<RequestStatuses>()
                .ToTable("RequestStatusView", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<ConfigValue>()
                .ToTable("ConfigValue", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<Property>()
                .ToTable("Property", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<PropertyFilter>()
                .ToTable("PropertyFilter", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<DeploymentRequest>()
                .ToTable("DeploymentRequest", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<ArchivedDeploymentRequest>(entity =>
            {
                entity.ToTable("DeploymentRequest", "archive", t => t.ExcludeFromMigrations());
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Id).ValueGeneratedNever();
                entity.Property(x => x.Environment).HasMaxLength(50);
            });

            modelBuilder.Entity<AccessControl>()
                .ToTable("AccessControl", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<DeploymentsByProjectMonth>()
                .ToTable("DeploymentsByProjectMonth", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<DeploymentsByProjectDate>()
                .ToTable("DeploymentsByProjectDate", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsEnvironmentUsage>()
                .ToTable("AnalyticsEnvironmentUsage", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsUserActivity>()
                .ToTable("AnalyticsUserActivity", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsTimePattern>()
                .ToTable("AnalyticsTimePattern", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsComponentUsage>()
                .ToTable("AnalyticsComponentUsage", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsDuration>()
                .ToTable("AnalyticsDuration", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsMonthlyOutcome>()
                .ToTable("AnalyticsMonthlyOutcome", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsEnvironmentWait>()
                .ToTable("AnalyticsEnvironmentWait", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsProjectDuration>()
                .ToTable("AnalyticsProjectDuration", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsComponentReliability>()
                .ToTable("AnalyticsComponentReliability", "deploy")
                .HasKey(x => x.Id);

            modelBuilder.Entity<AnalyticsRecoveryTime>()
                .ToTable("AnalyticsRecoveryTime", "deploy")
                .HasKey(x => x.Id);

            new AdGroupEntityTypeConfiguration().Configure(modelBuilder.Entity<AdGroup>());
            new AuditEntityTypeConfiguration().Configure(modelBuilder.Entity<Audit>());
            new AuditPropertyEntityTypeConfiguration().Configure(modelBuilder.Entity<AuditProperty>());
            new AuditScriptEntityTypeConfiguration().Configure(modelBuilder.Entity<AuditScript>());
            new BundledRequestsEntityTypeConfiguration().Configure(modelBuilder.Entity<BundledRequests>());
            new ComponentEntityTypeConfiguration().Configure(modelBuilder.Entity<Component>());
            new DaemonEntityTypeConfiguration().Configure(modelBuilder.Entity<Daemon>());
            new DatabaseEntityTypeConfiguration().Configure(modelBuilder.Entity<Database>());
            new DatabaseTagEntityTypeConfiguration().Configure(modelBuilder.Entity<DatabaseTag>());
            new DeploymentRequestProcessEntityTypeConfiguration().Configure(modelBuilder.Entity<DeploymentRequestProcess>());
            new DeploymentResultEntityTypeConfiguration().Configure(modelBuilder.Entity<DeploymentResult>());
            new EnvironmentComponentStatusEntityTypeConfiguration().Configure(modelBuilder.Entity<EnvironmentComponentStatus>());
            new EnvironmentEntityTypeConfiguration().Configure(modelBuilder.Entity<Environment>());
            new EnvironmentHistoryEntityTypeConfiguration().Configure(modelBuilder.Entity<EnvironmentHistory>());
            new EnvironmentUserEntityTypeConfiguration().Configure(modelBuilder.Entity<EnvironmentUser>());
            new PermissionEntityTypeConfiguration().Configure(modelBuilder.Entity<Permission>());
            new ProjectEntityTypeConfiguration().Configure(modelBuilder.Entity<Project>());
            new PropertyValueEntityTypeConfiguration().Configure(modelBuilder.Entity<PropertyValue>());
            new PropertyValueFilterEntityTypeConfiguration().Configure(modelBuilder.Entity<PropertyValueFilter>());
            new RefDataAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<RefDataAudit>());
            new RefDataAuditActionConfiguration().Configure(modelBuilder.Entity<RefDataAuditAction>());
            new DaemonAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<DaemonAudit>());
            new ContainerEntityTypeConfiguration().Configure(modelBuilder.Entity<Container>());
            new CloudResourceEntityTypeConfiguration().Configure(modelBuilder.Entity<CloudResource>());
            new ApiRegistrationEntityTypeConfiguration().Configure(modelBuilder.Entity<ApiRegistration>());
            new ContainerAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<ContainerAudit>());
            new CloudResourceAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<CloudResourceAudit>());
            new ApiRegistrationAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<ApiRegistrationAudit>());
            new DaemonObservationEntityTypeConfiguration().Configure(modelBuilder.Entity<DaemonObservation>());
            new ServerAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<ServerAudit>());
            new DatabaseAuditEntityTypeConfiguration().Configure(modelBuilder.Entity<DatabaseAudit>());
            new ScriptEntityTypeConfiguration().Configure(modelBuilder.Entity<Script>());
            new SecureKeyEntityTypeConfiguration().Configure(modelBuilder.Entity<SecureKey>());
            new ServerEntityTypeConfiguration().Configure(modelBuilder.Entity<Server>());
            new ServerTagEntityTypeConfiguration().Configure(modelBuilder.Entity<ServerTag>());
            new SqlPortEntityTypeConfiguration().Configure(modelBuilder.Entity<SqlPort>());
            new UserEntityTypeConfiguration().Configure(modelBuilder.Entity<User>());
            new DeploymentRequestAttemptEntityTypeConfiguration().Configure(modelBuilder.Entity<DeploymentRequestAttempt>());
            new DeploymentResultAttemptEntityTypeConfiguration().Configure(modelBuilder.Entity<DeploymentResultAttempt>());
        }

        public new DbSet<TEntity> Set<TEntity>() where TEntity : class => base.Set<TEntity>();

        public new EntityEntry<TEntity> Entry<TEntity>(TEntity entity) where TEntity : class
        {
            return base.Entry(entity);
        }

        public IEnumerable<SelectDeploymentsByProjectDateResultDbo> sp_Select_Deployments_By_Project_Date()
        {
            Database.SetCommandTimeout(0);
            return Database
                .SqlQuery<SelectDeploymentsByProjectDateResultDbo>(
                    $"[deploy].[sp_Select_Deployments_By_Project_Date]").ToList();
        }

        public IEnumerable<SelectDeploymentsByProjectMonthResultDbo> sp_Select_Deployments_By_Project_Month()
        {
            Database.SetCommandTimeout(0);
            return Database
                .SqlQuery<SelectDeploymentsByProjectMonthResultDbo>(
                    $"[deploy].[sp_Select_Deployments_By_Project_Month]").ToList();
        }

        public string AppendRequestLog(int id, string entry)
        {
            var requestId = new SqlParameter("requestId", id);
            var logEntry = new SqlParameter("logEntry", entry);
            var proc = "exec [deploy].[AppendRequestLog] @requestId,@logEntry";
            var result = Database.ExecuteSqlRaw(
                proc, requestId, logEntry).ToString();
            return result;
        }

        public DataSet GetGlobalProperties(string? propertyName)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@prop", SqlDbType.VarChar) {Value = propertyName},
            };
            return RunSp("deploy.get_global_properties", parameters);
        }

        public DataSet GetPropertyValuesForUser(string? environmentName, string? propertyName, string username, string spidList)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@env", SqlDbType.VarChar) {Value = environmentName},
                new SqlParameter("@prop", SqlDbType.VarChar) {Value = propertyName},
                new SqlParameter("@username", SqlDbType.VarChar) {Value = username},
                new SqlParameter("@spidList", SqlDbType.VarChar) {Value = spidList}
            };
            return RunSp("deploy.get_property_values_for_user_with_inheritance", parameters);
        }

        public DataSet GetEnvironmentProperties(string environmentName, string? propertyName)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@env", SqlDbType.VarChar) {Value = environmentName},
                new SqlParameter("@prop", SqlDbType.VarChar) {Value = propertyName}
            };
            return RunSp("deploy.get_environment_properties", parameters);
        }

        public DataSet GetPropertyValuesByName(string propertyName)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@prop", SqlDbType.VarChar) {Value = propertyName}
            };
            return RunSp("deploy.get_property_values_by_PropertyName", parameters);
        }

        public DataSet MapProjectToComponent(string projectName, string componentName)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@ProjectName", SqlDbType.VarChar) {Value = projectName},
                new SqlParameter("@ComponentName", SqlDbType.VarChar) {Value = componentName}
            };
            return RunSp("deploy.MapProjectToComponent", parameters);
        }

        public DataSet MapProjectToEnvironment(string projectName, string environmentName)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@ProjectName", SqlDbType.VarChar) {Value = projectName},
                new SqlParameter("@EnvironmentName", SqlDbType.VarChar) {Value = environmentName}
            };
            return RunSp("deploy.MapProjectToEnvironment", parameters);
        }

        public DataSet InsertProjectComponentByName(string projectName, string componentName,
            string parentComponentName, string scriptName, string scriptPath)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@P_Name", SqlDbType.VarChar) {Value = projectName},
                new SqlParameter("@P_ComponentName", SqlDbType.VarChar) {Value = componentName},
                new SqlParameter("@P_ParentComponentName", SqlDbType.VarChar) {Value = parentComponentName},
                new SqlParameter("@P_ScriptName", SqlDbType.VarChar) {Value = scriptName},
                new SqlParameter("@P_ScriptPath", SqlDbType.VarChar) {Value = scriptPath}
            };
            return RunSp("deploy.sp_Insert_ProjectComponentByName", parameters);
        }

        public DataSet InsertComponent(string componentName, string parentComponentName)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@ComponentName", SqlDbType.VarChar) {Value = componentName}
            };
            if (!string.IsNullOrWhiteSpace(parentComponentName))
                parameters.Add(
                    new SqlParameter("@ParentComponentName", SqlDbType.VarChar) { Value = parentComponentName });
            return RunSp("deploy.InsertComponent", parameters);
        }

        public DataSet RunSp(string spName, List<SqlParameter> parameters)
        {
            using var connection = new SqlConnection(Database.GetConnectionString());
            using var cmd = new SqlCommand
            {
                CommandText = spName,
                CommandType = CommandType.StoredProcedure,
                Connection = connection
            };
            parameters.ForEach(p => cmd.Parameters.Add(p));
            using (var da = new SqlDataAdapter(cmd))
            {
                var ds = new DataSet();
                da.Fill(ds);
                return ds;
            }
        }

        public IEnumerable<ConfigValue> GetAllConfigValues()
        {
            return ConfigValues.ToList();
        }

        public IList<EnvironmentChainItemDto> GetFullEnvironmentChain(int environmentId, bool onlyParents = false)
        {
            var parameters = new List<SqlParameter>
            {
                new SqlParameter("@EnvironmentId", SqlDbType.Int) {Value = environmentId},
                new SqlParameter("@onlyParents", SqlDbType.Bit) {Value = onlyParents},
            };
            var ds = RunSp("deploy.GetFullEnvironmentChain", parameters);

            var result = new List<EnvironmentChainItemDto>(ds.Tables[0].Rows.Count);
            for (var i = 0; i < ds.Tables[0].Rows.Count; i++)
            {
                var row = ds.Tables[0].Rows[i];
                var env = new EnvironmentChainItemDto
                {
                    Id = Convert.ToInt32(row["Id"]),
                    ParentId = row["ParentId"] == DBNull.Value ? (int?)null : Convert.ToInt32(row["ParentId"]),
                    Name = row["Name"].ToString(),
                    IsProd = Convert.ToBoolean(row["IsProd"]),
                    Secure = Convert.ToBoolean(row["Secure"]),
                    Owner = row["Owner"].ToString(),
                    ObjectId = Guid.Parse(row["ObjectId"].ToString())
                };
                result.Add(env);
            }

            return result;
        }
    }

    public class ArchivedDeploymentRequest
    {
        public int Id { get; set; }
        public string? Environment { get; set; }
    }
}