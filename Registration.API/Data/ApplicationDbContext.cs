using Microsoft.EntityFrameworkCore;
using Registration.API.Models;
using RegistrationEntity = Registration.API.Models.Registration;

namespace Registration.API.Data;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<Student> Students => Set<Student>();

    public DbSet<RegistrationEntity> Registrations => Set<RegistrationEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Student>(entity =>
        {
            entity.ToTable("Students");

            entity.HasKey(student => student.Id);

            entity.Property(student => student.StudentCode)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(student => student.FullName)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(student => student.Email)
                .HasMaxLength(150)
                .IsRequired();

            entity.Property(student => student.CreatedAt)
                .HasColumnType("datetime2")
                .IsRequired();

            entity.HasIndex(student => student.StudentCode)
                .IsUnique();
        });

        modelBuilder.Entity<RegistrationEntity>(entity =>
        {
            entity.ToTable("Registrations", table =>
                table.HasCheckConstraint(
                    "CK_Registrations_Status",
                    "[Status] IN (0, 1, 2, 3)"));

            entity.HasKey(registration => registration.Id);

            entity.Property(registration => registration.StudentId)
                .IsRequired();

            entity.Property(registration => registration.CourseSectionId)
                .IsRequired();

            entity.Property(registration => registration.ReservationId)
                .HasColumnType("uniqueidentifier")
                .IsRequired(false);

            entity.Property(registration => registration.RegisteredAt)
                .HasColumnType("datetime2")
                .IsRequired();

            entity.Property(registration => registration.Status)
                .IsConcurrencyToken()
                .IsRequired();

            entity.HasOne(registration => registration.Student)
                .WithMany(student => student.Registrations)
                .HasForeignKey(registration => registration.StudentId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(registration => registration.ReservationId)
                .IsUnique()
                .HasFilter("[ReservationId] IS NOT NULL")
                .HasDatabaseName("UX_Registrations_ReservationId");

            entity.HasIndex(registration => new
                {
                    registration.StudentId,
                    registration.CourseSectionId
                })
                .IsUnique()
                .HasFilter("[Status] IN (0, 1, 3)")
                .HasDatabaseName("UX_Registrations_NonTerminal_Student_CourseSection");
        });
    }
}
