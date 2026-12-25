using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// PostgreSQL entity for connector-imported food entries.
/// </summary>
[Table("connector_food_entries")]
public class ConnectorFoodEntryEntity : ITenantScoped, ISystemTimestamped
{
    /// <summary>
    /// Identifier of the tenant this food entry belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Primary key - UUID Version 7 for time-ordered, globally unique identification
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Source connector identifier (e.g., "myfitnesspal-connector")
    /// </summary>
    [Column("connector_source")]
    [MaxLength(ColumnLengths.ConnectorFoodEntry.ConnectorSource)]
    public string ConnectorSource { get; set; } = string.Empty;

    /// <summary>
    /// Entry ID from the connector source
    /// </summary>
    [Column("external_entry_id")]
    [MaxLength(ColumnLengths.ConnectorFoodEntry.ExternalEntryId)]
    public string ExternalEntryId { get; set; } = string.Empty;

    /// <summary>
    /// Food ID from the connector source
    /// </summary>
    [Column("external_food_id")]
    [MaxLength(ColumnLengths.ConnectorFoodEntry.ExternalFoodId)]
    public string ExternalFoodId { get; set; } = string.Empty;

    /// <summary>
    /// Linked food record in Nocturne
    /// </summary>
    [Column("food_id")]
    public Guid? FoodId { get; set; }

    /// <summary>
    /// The name of the food as the connector source sent it, null on a row stored before it was recorded
    /// </summary>
    [Column("food_name")]
    [MaxLength(ColumnLengths.ConnectorFoodEntry.FoodName)]
    [FitToColumn]
    public string? FoodName { get; set; }

    /// <summary>
    /// When the food was consumed
    /// </summary>
    [Column("consumed_at")]
    public DateTimeOffset ConsumedAt { get; set; }

    /// <summary>
    /// When the food was logged in the connector source
    /// </summary>
    [Column("logged_at")]
    public DateTimeOffset? LoggedAt { get; set; }

    /// <summary>
    /// Meal name (Breakfast/Lunch/Dinner/Snack)
    /// </summary>
    [Column("meal_name")]
    [MaxLength(ColumnLengths.ConnectorFoodEntry.MealName)]
    [FitToColumn]
    public string MealName { get; set; } = string.Empty;

    /// <summary>
    /// Total carbs for the entry, when the source reports them
    /// </summary>
    [Column("carbs")]
    public decimal? Carbs { get; set; }

    /// <summary>
    /// Total protein for the entry, when the source reports it
    /// </summary>
    [Column("protein")]
    public decimal? Protein { get; set; }

    /// <summary>
    /// Total fat for the entry, when the source reports it
    /// </summary>
    [Column("fat")]
    public decimal? Fat { get; set; }

    /// <summary>
    /// Energy in kilojoules for the consumed serving, when the source reports it
    /// </summary>
    [Column("energy")]
    public decimal? Energy { get; set; }

    /// <summary>
    /// Dietary fibre in grams for the entry, when the source reports it
    /// </summary>
    [Column("fiber")]
    public decimal? Fiber { get; set; }

    /// <summary>
    /// Every nutrient the source reported (<see cref="Core.Models.ConnectorFoodEntry.Nutrients"/>), serialized
    /// </summary>
    [Column("nutrients", TypeName = "jsonb")]
    public string? Nutrients { get; set; }

    /// <summary>
    /// Number of servings for the entry
    /// </summary>
    [Column("servings")]
    public decimal Servings { get; set; }

    /// <summary>
    /// Serving description provided by the connector
    /// </summary>
    [Column("serving_description")]
    [MaxLength(ColumnLengths.ConnectorFoodEntry.ServingDescription)]
    [FitToColumn]
    public string? ServingDescription { get; set; }

    /// <summary>
    /// Entry status (pending/matched/standalone/deleted)
    /// </summary>
    [Column("status")]
    [MaxLength(20)]
    public ConnectorFoodEntryStatus Status { get; set; } = ConnectorFoodEntryStatus.Pending;

    /// <summary>
    /// The carb intake this entry was matched to. Set only while <see cref="Status"/> is
    /// <see cref="ConnectorFoodEntryStatus.Matched"/>, or <see cref="ConnectorFoodEntryStatus.Deleted"/> on the row a
    /// purge left of a matched entry (<see cref="Repositories.ConnectorFoodEntryRepository.PurgeSourceAsync"/>), and
    /// null on a row matched before it was recorded.
    /// </summary>
    [Column("matched_carb_intake_id")]
    public Guid? MatchedCarbIntakeId { get; set; }

    /// <summary>
    /// When the entry status was resolved
    /// </summary>
    [Column("resolved_at")]
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>
    /// System-generated creation timestamp for audit tracking
    /// </summary>
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    /// <summary>
    /// System-generated update timestamp for audit tracking
    /// </summary>
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }

    /// <summary>
    /// Navigation property to food
    /// </summary>
    public FoodEntity? Food { get; set; }

}
