using Eve.Services.Core;
using Xunit;

namespace Eve.Services.Core.Tests;

public sealed class ContractFeesCalculatorTests
{
    [Fact]
    public void Public_item_exchange_uses_minimum_charges_and_a_public_deposit()
    {
        var fees = ContractFeesCalculator.Calculate(1, 0, 1_000_000m, 0m, 1440, 0, 0, 1m);

        Assert.Equal(0.004m, fees.BrokerFeeRate);
        Assert.Equal(10_000L, fees.BrokerFee);
        Assert.Equal(0.01m, fees.SalesTaxRate);
        Assert.Equal(10_000L, fees.SalesTax);
        Assert.Equal(100_000L, fees.Deposit);
    }

    [Fact]
    public void Private_courier_has_a_flat_broker_fee_and_no_public_tax_or_deposit()
    {
        var fees = ContractFeesCalculator.Calculate(3, 1, 10_000_000m, 0m, 1440, 0, 0, 1m);

        Assert.Equal(0m, fees.BrokerFeeRate);
        Assert.Equal(10_000L, fees.BrokerFee);
        Assert.Equal(0m, fees.SalesTaxRate);
        Assert.Equal(0L, fees.SalesTax);
        Assert.Equal(0L, fees.Deposit);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(1, 3)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    [InlineData(3, 3)]
    public void Every_nonpublic_availability_uses_the_fixed_broker_fee(short contractType,short availability)
    {
        var fees = ContractFeesCalculator.Calculate(contractType,availability,250_000_000m,100_000_000m,
            20_160,5,5,0.2m);

        Assert.Equal(0m,fees.BrokerFeeRate);
        Assert.Equal(10_000m,fees.BrokerFee);
        Assert.Equal(0m,fees.SalesTaxRate);
        Assert.Equal(0L,fees.SalesTax);
        Assert.Equal(0L,fees.Deposit);
    }

    [Fact]
    public void Public_courier_uses_the_tenth_cost_deposit_minimum()
    {
        var fees = ContractFeesCalculator.Calculate(3, 0, 10_000_000m, 0m, 1440, 0, 0, 1m);

        Assert.Equal(10_000L, fees.Deposit);
    }

    [Theory]
    [InlineData(2_500_499, 11_001)]
    [InlineData(2_501_250, 11_006)]
    public void Broker_fee_truncates_before_duration_and_rounds_the_confirmation_to_whole_isk(int price, int expected)
    {
        var fees = ContractFeesCalculator.Calculate(1, 0, price, 0m, 4320, 0, 0, 1m);
        Assert.Equal((decimal)expected, fees.BrokerFee);
    }

    [Fact]
    public void Three_day_listing_applies_duration_once_to_the_charge()
    {
        var fees = ContractFeesCalculator.Calculate(1, 0, 100_000_000m, 0m, 4320, 0, 0, 1m);

        Assert.Equal(0.005m, fees.BrokerFeeRate);
        Assert.Equal(440_000L, fees.BrokerFee);
    }

    [Theory]
    [InlineData(0, 1, 1440)]
    [InlineData(4, 1, 1440)]
    [InlineData(1, 4, 1440)]
    [InlineData(1, 1, 0)]
    public void Invalid_type_availability_or_expiry_is_rejected(short contractType, short availability, int minutes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ContractFeesCalculator.Calculate(contractType, availability, 0m, 0m, minutes, 0, 0, 1m));
    }
}
