using System.Diagnostics.CodeAnalysis;
using MagicStats.Api.Shared;
using MagicStats.Persistence.EfCore.Context;
using MagicStats.Persistence.EfCore.Entities;
using MagicStats.Scryfall.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

public class ImportCardsFromScryfallApi : IEndpoint
{
    public static void Map(IEndpointRouteBuilder app) => app
        .MapPost("/scryfall/sync", Handle)
        .WithSummary("Synchronize commander cards directly from Scryfall");

    private const int BatchSize = 1000;

    public record Result(
        int Processed,
        int FailedToDeserialize,
        int Commanders,
        int Updated,
        int New,
        int Deleted,
        int CouldNotDelete);

    private static async Task<Ok<Result>> Handle(
        ScryfallApiClient scryfall,
        StatsDbContext dbContext,
        CancellationToken ct)
    {
        var batch = new List<CommanderCard>(BatchSize);

        var failedToDeserialize = 0;
        var processed = 0;
        var commanders = 0;
        var updatedCards = 0;
        var newCards = 0;

        var updateId = Guid.NewGuid();

        await foreach (var card in scryfall.GetCommanderCardsAsync(ct))
        {
            processed++;

            if (card is null)
            {
                failedToDeserialize++;
                continue;
            }

            commanders++;

            try
            {
                var own = MapToOwn(card);

                own.UpdateId = updateId;
                own.LastUpdateTimestamp = DateTimeOffset.UtcNow;

                batch.Add(own);
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    $"Failed to map card {card.Name} ({card.Id}): {e.Message}");
            }

            if (batch.Count == BatchSize)
            {
                var (updated, added) = await ProcessBatch(
                    batch,
                    updateId,
                    dbContext,
                    ct);

                updatedCards += updated;
                newCards += added;

                batch.Clear();
            }
        }

        // Process remaining cards.
        var (finalUpdated, finalAdded) = await ProcessBatch(
            batch,
            updateId,
            dbContext,
            ct);

        updatedCards += finalUpdated;
        newCards += finalAdded;

        // Delete cards that were not present in the latest Scryfall results
        // and are not assigned to any commanders or partners.
        var deleted = await dbContext.CommanderCards
            .Where(c =>
                c.UpdateId != updateId &&
                c.AssignedCommanders.Count == 0 &&
                c.AssignedPartners.Count == 0)
            .ExecuteDeleteAsync(ct);

        var couldNotDelete = await dbContext.CommanderCards
            .Where(c => c.UpdateId != updateId)
            .CountAsync(ct);

        return TypedResults.Ok(
            new Result(
                Processed: processed,
                FailedToDeserialize: failedToDeserialize,
                Commanders: commanders,
                Updated: updatedCards,
                New: newCards,
                Deleted: deleted,
                CouldNotDelete: couldNotDelete));
    }

    private static async Task<(int Updated, int New)> ProcessBatch(
        List<CommanderCard> batch,
        Guid updateId,
        StatsDbContext dbContext,
        CancellationToken ct)
    {
        if (batch.Count == 0)
            return (0, 0);

        var existingCards = await dbContext.CommanderCards
            .Where(existing =>
                batch.Select(newCard => newCard.ScryfallId)
                    .Contains(existing.ScryfallId))
            .ToDictionaryAsync(
                c => c.ScryfallId,
                c => c,
                ct);

        var updatedCards = 0;
        var newCards = 0;

        foreach (var batchCard in batch)
        {
            if (existingCards.TryGetValue(
                    batchCard.ScryfallId,
                    out var existingCard))
            {
                existingCard.UpdateFromOther(
                    batchCard,
                    updateId,
                    DateTimeOffset.UtcNow);

                dbContext.CommanderCards.Update(existingCard);

                updatedCards++;
            }
            else
            {
                await dbContext.CommanderCards.AddAsync(
                    batchCard,
                    ct);

                newCards++;
            }
        }

        await dbContext.SaveChangesAsync(ct);

        return (updatedCards, newCards);
    }

    private static CommanderCard MapToOwn(Card card)
    {
        var firstFace = card.ImageUris
                        ?? card.CardFaces?[0].ImageUris
                        ?? throw new ArgumentException(
                            $"Card doesn't have image URIs: " +
                            $"{card.ScryfallUri}, {card.Id}, {card.Name}");

        var otherFace = card.CardFaces?[1].ImageUris;

        return new CommanderCard
        {
            ScryfallId = card.Id,
            Name = card.Name,
            ScryfallUri = card.ScryfallUri,
            ImageUris = MapImageUris(firstFace),
            OtherFaceUris = MapImageUris(otherFace),
        };
    }

    [return: NotNullIfNotNull(nameof(imageUris))]
    private static MagicStats.Persistence.EfCore.Entities.ImageUris? MapImageUris(
        MagicStats.Scryfall.Models.ImageUris? imageUris)
    {
        if (imageUris is null)
            return null;

        return new MagicStats.Persistence.EfCore.Entities.ImageUris
        {
            Png = imageUris.Png,
            BorderCrop = imageUris.BorderCrop,
            ArtCrop = imageUris.ArtCrop,
            Large = imageUris.Large,
            Normal = imageUris.Normal,
            Small = imageUris.Small,
        };
    }
}