using FluentValidation.Results;
using Shouldly;
using Trellis.Application.Features.Outbox.ListDeadLetters;
using Xunit;

namespace Trellis.Application.UnitTests.Features.Outbox;

/// <summary>The outbox's one validator: the dead-letter list's paging bounds, the same as every list's (page 1..10000, pageSize 1..100).</summary>
public sealed class OutboxCommandValidatorTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(10_000, 100)]
    public void ListDeadLetters_accepts_paging_at_its_bounds(int page, int pageSize)
        => Validate(new ListDeadLettersQuery(page, pageSize)).IsValid.ShouldBeTrue();

    [Theory]
    [InlineData(0, 20, nameof(ListDeadLettersQuery.Page))]
    [InlineData(10_001, 20, nameof(ListDeadLettersQuery.Page))]
    [InlineData(1, 0, nameof(ListDeadLettersQuery.PageSize))]
    [InlineData(1, 101, nameof(ListDeadLettersQuery.PageSize))]
    public void ListDeadLetters_rejects_paging_past_its_bounds_naming_the_member(int page, int pageSize, string member)
    {
        ValidationResult result = Validate(new ListDeadLettersQuery(page, pageSize));

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldHaveSingleItem().PropertyName.ShouldBe(member);
    }

    private static ValidationResult Validate(ListDeadLettersQuery query) => new ListDeadLettersQueryValidator().Validate(query);
}
