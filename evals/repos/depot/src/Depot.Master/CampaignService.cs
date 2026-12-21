using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires campaigns.</summary>
    public sealed class CampaignService
    {
        readonly CampaignRepository _items;
        readonly IdGenerator _ids;

        public CampaignService(CampaignRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("CAM");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Campaign campaign)
        {
            var problems = CampaignValidator.Check(campaign);
            if (problems.Count > 0) throw new DomainException("CAMPAIGN_INVALID", string.Join(" ", problems));
            if (_items.FindByName(campaign.Name) is { } other && other.Id != campaign.Id && other.Active)
            {
                throw new DomainException("CAMPAIGN_EXISTS", $"{other.Id} already has the name {campaign.Name}.");
            }

            _items.Save(campaign);
        }

        public void Retire(string id)
        {
            var campaign = _items.Get(id);
            if (!campaign.Active) throw new DomainException("CAMPAIGN_RETIRED", $"{campaign.Id} is already retired.");
            campaign.Active = false;
            _items.Save(campaign);
        }

        public void Restore(string id)
        {
            var campaign = _items.Get(id);
            campaign.Active = true;
            Save(campaign);
        }

        public string Export()
        {
            var writer = new StringWriter();
            CampaignCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = CampaignCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => CampaignValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("CAMPAIGN_IMPORT", string.Join("\n", wrong));
            foreach (var campaign in read) Save(campaign);
            return read.Count;
        }
    }
}
