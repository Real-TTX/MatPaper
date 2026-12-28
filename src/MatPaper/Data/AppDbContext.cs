using Microsoft.EntityFrameworkCore;

namespace MatPaper.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    public DbSet<Role> Roles => Set<Role>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<StorageLocation> StorageLocations => Set<StorageLocation>();
    public DbSet<Correspondent> Correspondents => Set<Correspondent>();
    public DbSet<Recipient> Recipients => Set<Recipient>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<BlockedDocument> BlockedDocuments => Set<BlockedDocument>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<DocumentType> DocumentTypes => Set<DocumentType>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentTag> DocumentTags => Set<DocumentTag>();
    public DbSet<DocumentShare> DocumentShares => Set<DocumentShare>();
    public DbSet<ProjectShare> ProjectShares => Set<ProjectShare>();
    public DbSet<ImportTask> ImportTasks => Set<ImportTask>();
    public DbSet<ImportGroup> ImportGroups => Set<ImportGroup>();
    public DbSet<ExportTask> ExportTasks => Set<ExportTask>();
    public DbSet<DocumentForward> DocumentForwards => Set<DocumentForward>();
    public DbSet<TaskRun> TaskRuns => Set<TaskRun>();
    public DbSet<ShareLink> ShareLinks => Set<ShareLink>();
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<DeviceLink> DeviceLinks => Set<DeviceLink>();
    public DbSet<DocumentTombstone> DocumentTombstones => Set<DocumentTombstone>();

    /// <summary>Saves, with the notes of documents somebody may have lost sight of (<see cref="Services.DocumentTombstones"/>).</summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        await Services.DocumentTombstones.NoteAsync(this, cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <inheritdoc cref="SaveChangesAsync(bool, CancellationToken)"/>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        Services.DocumentTombstones.NoteAsync(this, CancellationToken.None).GetAwaiter().GetResult();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasPostgresExtension("pg_trgm");

        modelBuilder.Entity<Role>().ToTable("Role");
        modelBuilder.Entity<User>().ToTable("User");
        modelBuilder.Entity<UserSession>().ToTable("UserSession");
        modelBuilder.Entity<StorageLocation>().ToTable("StorageLocation");
        modelBuilder.Entity<Correspondent>().ToTable("Correspondent");
        modelBuilder.Entity<Recipient>().ToTable("Recipient");
        modelBuilder.Entity<Tag>().ToTable("Tag");
        modelBuilder.Entity<Project>().ToTable("Project");
        modelBuilder.Entity<DocumentType>().ToTable("DocumentType");
        modelBuilder.Entity<Document>().ToTable("Document");
        modelBuilder.Entity<DocumentTag>().ToTable("DocumentTag");
        modelBuilder.Entity<DocumentShare>().ToTable("DocumentShare");
        modelBuilder.Entity<ProjectShare>().ToTable("ProjectShare");
        modelBuilder.Entity<ImportTask>().ToTable("ImportTask");
        modelBuilder.Entity<ImportGroup>().ToTable("ImportGroup");
        modelBuilder.Entity<ExportTask>().ToTable("ExportTask");
        modelBuilder.Entity<DocumentForward>().ToTable("DocumentForward");
        modelBuilder.Entity<TaskRun>().ToTable("TaskRun");
        modelBuilder.Entity<ShareLink>().ToTable("ShareLink");
        modelBuilder.Entity<Connection>().ToTable("Connection");
        modelBuilder.Entity<ApiKey>().ToTable("ApiKey");
        modelBuilder.Entity<DeviceLink>().ToTable("DeviceLink");
        modelBuilder.Entity<DocumentTombstone>().ToTable("DocumentTombstone");

        // A document goes through a rule once.
        modelBuilder.Entity<DocumentForward>(entity =>
        {
            entity.HasIndex(f => new { f.ExportTaskId, f.DocumentId }).IsUnique();
            entity.HasIndex(f => f.DocumentId);
            entity.HasOne(f => f.ExportTask).WithMany().HasForeignKey(f => f.ExportTaskId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.Document).WithMany().HasForeignKey(f => f.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // A key is looked up by its prefix, then its hash is compared.
        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.HasIndex(k => k.KeyPrefix).IsUnique();
            entity.HasIndex(k => k.UserId);
            entity.Property(k => k.Name).HasMaxLength(100);
            entity.Property(k => k.KeyPrefix).HasMaxLength(20);
            entity.Property(k => k.KeyHash).HasMaxLength(64);
            entity.Property(k => k.Client).HasMaxLength(40);
            entity.Property(k => k.DeviceName).HasMaxLength(120);
            entity.HasOne(k => k.User).WithMany().HasForeignKey(k => k.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // GET /api/v1/documents/removed asks for the notes of one person since a moment.
        modelBuilder.Entity<DocumentTombstone>(entity =>
        {
            entity.HasIndex(t => new { t.UserId, t.Date });
            entity.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // A device finds its sign-in by the hash of its code, the confirm page by the code the person types.
        modelBuilder.Entity<DeviceLink>(entity =>
        {
            entity.HasIndex(d => d.DeviceCodeHash).IsUnique();
            entity.HasIndex(d => d.UserCode);
            entity.Property(d => d.DeviceCodeHash).HasMaxLength(64);
            entity.Property(d => d.UserCode).HasMaxLength(9);
            entity.Property(d => d.Client).HasMaxLength(40);
            entity.Property(d => d.DeviceName).HasMaxLength(120);
            entity.HasOne<User>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<User>()
            .HasIndex(u => u.Username)
            .IsUnique();

        // One local account per person of MatIdentity.
        modelBuilder.Entity<User>()
            .HasIndex(u => u.ExternalSubject)
            .IsUnique()
            .HasFilter("\"ExternalSubject\" IS NOT NULL");

        modelBuilder.Entity<User>()
            .Property(u => u.ExternalSubject)
            .HasMaxLength(200);

        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.Token)
            .IsUnique();

        // The back-channel logout of MatIdentity finds the sessions of a sid.
        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.IdentitySessionId);

        modelBuilder.Entity<UserSession>()
            .Property(s => s.IdentitySessionId)
            .HasMaxLength(200);

        modelBuilder.Entity<Document>()
            .HasIndex(d => d.Token)
            .IsUnique();

        modelBuilder.Entity<Document>()
            .HasIndex(d => d.ImportTaskId);

        modelBuilder.Entity<Document>()
            .Property(d => d.Recognition)
            .HasColumnType("jsonb");

        modelBuilder.Entity<ShareLink>()
            .HasIndex(s => s.Token)
            .IsUnique();

        modelBuilder.Entity<DocumentTag>()
            .HasIndex(dt => new { dt.DocumentId, dt.TagId })
            .IsUnique();

        modelBuilder.Entity<Document>()
            .HasIndex(d => d.OwnerId);

        modelBuilder.Entity<Document>()
            .HasOne(d => d.Owner)
            .WithMany()
            .HasForeignKey(d => d.OwnerId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Document>()
            .HasMany(d => d.Shares)
            .WithOne(s => s.Document!)
            .HasForeignKey(s => s.DocumentId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<DocumentShare>()
            .HasOne(s => s.User)
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<DocumentShare>()
            .HasIndex(s => new { s.DocumentId, s.UserId })
            .IsUnique();

        modelBuilder.Entity<Project>()
            .HasIndex(p => p.OwnerId);

        modelBuilder.Entity<Project>()
            .HasOne(p => p.Owner)
            .WithMany()
            .HasForeignKey(p => p.OwnerId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Project>()
            .HasMany(p => p.Shares)
            .WithOne(s => s.Project!)
            .HasForeignKey(s => s.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ProjectShare>()
            .HasOne(s => s.User)
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ProjectShare>()
            .HasIndex(s => new { s.ProjectId, s.UserId })
            .IsUnique();

        modelBuilder.Entity<StorageLocation>()
            .HasOne(s => s.Connection)
            .WithMany()
            .HasForeignKey(s => s.ConnectionId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<StorageLocation>()
            .HasOne(s => s.DefaultOwner)
            .WithMany()
            .HasForeignKey(s => s.DefaultOwnerId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Document>(entity =>
        {
            entity.HasGeneratedTsVectorColumn(
                    d => d.SearchVector!,
                    "german",
                    d => new { d.Title, d.OcrText })
                .HasIndex(d => d.SearchVector)
                .HasMethod("GIN");

            // A storage search asks "which paths in this location do I already know?" —
            // deliberately not unique: a soft-deleted row keeps its path as a tombstone.
            entity.HasIndex(d => new { d.StorageLocationId, d.RelativePath });

            // The inbox list, the nav badge and the dashboard counter all run this predicate.
            entity.HasIndex(d => new { d.OwnerId, d.ReviewState, d.UpdateState });

            // Duplicate detection when a found document is analysed.
            entity.HasIndex(d => d.ContentHash);

            // The number of the paper original is, within its number range, the number of one document - a deleted one
            // gives it up (UpdateState 0 = Deleted), so the sticker can go on the next sheet.
            entity.Property(d => d.ArchiveNumberPrefix).HasMaxLength(Services.Barcodes.ArchiveNumberRange.MaxPrefixLength);
            entity.HasIndex(d => new { d.ArchiveNumberPrefix, d.ArchiveSerialNumber })
                .IsUnique()
                .HasFilter("\"ArchiveSerialNumber\" IS NOT NULL AND \"UpdateState\" <> 0");
        });

        var seedTimestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        modelBuilder.Entity<Role>().HasData(
            new Role { Id = 1, Name = "Admin", CreateDate = seedTimestamp, CreateUserId = null, UpdateDate = seedTimestamp, UpdateUserId = null },
            new Role { Id = 2, Name = "User", CreateDate = seedTimestamp, CreateUserId = null, UpdateDate = seedTimestamp, UpdateUserId = null },
            new Role { Id = 3, Name = "Anonymous", CreateDate = seedTimestamp, CreateUserId = null, UpdateDate = seedTimestamp, UpdateUserId = null });

        var documentTypeNames = new[]
        {
            "Rechnung", "Angebot", "Anfrage", "Auftragsbestätigung", "Lieferschein",
            "Vertrag", "Mahnung", "Kontoauszug", "Bescheid", "Sonstiges"
        };

        var documentTypes = new DocumentType[documentTypeNames.Length];
        for (var i = 0; i < documentTypeNames.Length; i++)
        {
            documentTypes[i] = new DocumentType
            {
                Id = i + 1,
                Name = documentTypeNames[i],
                UpdateState = UpdateState.Created,
                CreateDate = seedTimestamp,
                CreateUserId = null,
                UpdateDate = seedTimestamp,
                UpdateUserId = null
            };
        }

        modelBuilder.Entity<DocumentType>().HasData(documentTypes);
    }
}
