using Microsoft.EntityFrameworkCore;
using CourseCapacity.Service.Models;

namespace CourseCapacity.Service.Data;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<CourseSection> CourseSections => Set<CourseSection>();

    public DbSet<CapacityReservation> CapacityReservations => Set<CapacityReservation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<CourseSection>(entity =>
        {
            entity.ToTable("CourseSections", table =>
            {
                table.HasCheckConstraint(
                    "CK_CourseSections_Capacity_NonNegative",
                    "[Capacity] >= 0");
                table.HasCheckConstraint(
                    "CK_CourseSections_RegisteredCount_WithinCapacity",
                    "[RegisteredCount] >= 0 AND [RegisteredCount] <= [Capacity]");
            });

            entity.HasKey(courseSection => courseSection.Id);

            entity.Property(courseSection => courseSection.Id)
                .ValueGeneratedOnAdd();

            entity.Property(courseSection => courseSection.CourseCode)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(courseSection => courseSection.CourseName)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(courseSection => courseSection.SectionCode)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(courseSection => courseSection.Capacity)
                .IsRequired();

            entity.Property(courseSection => courseSection.RegisteredCount)
                .IsRequired();

            entity.Property(courseSection => courseSection.Semester)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(courseSection => courseSection.CreatedAt)
                .HasColumnType("datetime2")
                .IsRequired();

            entity.HasIndex(courseSection => new
                {
                    courseSection.CourseCode,
                    courseSection.SectionCode,
                    courseSection.Semester
                })
                .IsUnique();
        });

        modelBuilder.Entity<CapacityReservation>(entity =>
        {
            entity.ToTable("CapacityReservations", table =>
                table.HasCheckConstraint(
                    "CK_CapacityReservations_Status",
                    "[Status] IN (1, 2)"));

            entity.HasKey(reservation => reservation.ReservationId);

            entity.Property(reservation => reservation.ReservationId)
                .HasColumnType("uniqueidentifier")
                .ValueGeneratedNever();

            entity.Property(reservation => reservation.CourseSectionId)
                .IsRequired();

            entity.Property(reservation => reservation.Status)
                .IsRequired();

            entity.Property(reservation => reservation.CreatedAt)
                .HasColumnType("datetime2")
                .IsRequired();

            entity.Property(reservation => reservation.ReleasedAt)
                .HasColumnType("datetime2");

            entity.HasOne(reservation => reservation.CourseSection)
                .WithMany()
                .HasForeignKey(reservation => reservation.CourseSectionId)
                .OnDelete(DeleteBehavior.Restrict)
                .IsRequired();

            entity.HasIndex(reservation => reservation.CourseSectionId);
        });
    }
}
