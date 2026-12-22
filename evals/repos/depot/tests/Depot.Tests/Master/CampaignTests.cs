using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class CampaignTests
    {
        static Campaign Sample(string id) => new(id) { Name = "Name one", Starts = new DateTime(2026, 1, 5), Ends = new DateTime(2026, 12, 31), Budget = 1, Percent = 0, Public = true };

        static CampaignService Service(out CampaignRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new CampaignRepository(clock);
            return new CampaignService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var campaign = Sample("CAM-1");
            campaign.Name = "";
            Assert.Contains("Name is needed.", CampaignValidator.Check(campaign));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var campaign = Sample("CAM-1");
            campaign.Name = new string('x', 61);
            Assert.Contains("Name has at most 60 characters.", CampaignValidator.Check(campaign));
        }

        [Fact]
        public void Ends_is_checked_3()
        {
            var campaign = Sample("CAM-1");
            campaign.Ends = new DateTime(2025, 1, 1);
            Assert.Contains("Ends cannot be before starts.", CampaignValidator.Check(campaign));
        }

        [Fact]
        public void Budget_is_checked_4()
        {
            var campaign = Sample("CAM-1");
            campaign.Budget = -1;
            Assert.Contains("Budget must be at least 0.", CampaignValidator.Check(campaign));
        }

        [Fact]
        public void Percent_is_checked_5()
        {
            var campaign = Sample("CAM-1");
            campaign.Percent = 51;
            Assert.Contains("Percent must be between 0 and 50.", CampaignValidator.Check(campaign));
        }

        [Fact]
        public void Export_and_import_keep_every_value()
        {
            var service = Service(out _);
            service.Save(Sample(service.NewId()));
            var csv = service.Export();
            var other = Service(out var items);
            Assert.Equal(1, other.Import(csv));
            Assert.Equal(csv, other.Export());
            Assert.Equal(1, items.Count);
        }

        [Fact]
        public void A_retired_one_makes_room_for_another()
        {
            var service = Service(out var items);
            service.Save(Sample("CAM-1"));
            Assert.Equal("CAMPAIGN_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("CAM-2"))).Code);
            service.Retire("CAM-1");
            service.Save(Sample("CAM-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
