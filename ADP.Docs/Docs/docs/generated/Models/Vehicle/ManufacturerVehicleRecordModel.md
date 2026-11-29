---
hide:
    - toc
---
What the manufacturer says about one vehicle, as a host read it from the manufacturer's own source.
 It is a raw record beside the distributor's own: it never makes a vehicle authorized, and nothing the
 distributor owns is changed by it. Each host loads its own records, one per VIN and source.

| Property | Summary |
|----------|---------|
| VIN <div><strong>``string``</strong></div> | The Vehicle Identification Number (VIN) this record describes. |
| BrandHashID <div><strong>``string``</strong></div> | The Brand Hash ID from the Identity System. It says in which brand the colour codes are looked up. |
| Katashiki <div><strong>``string``</strong></div> | The full Katashiki as the manufacturer writes it. |
| CatalogCode <div><strong>``string``</strong></div> | The manufacturer's catalogue the vehicle belongs to. |
| ModelDescription <div><strong>``string``</strong></div> | The manufacturer's own model name. It may be a catalogue family and not a sales name. |
| ProductionDate <div><strong>``DateTime?``</strong></div> | The date the manufacturer gives for the vehicle's production. A source that knows only the month gives its first day. |
| EngineCode <div><strong>``string``</strong></div> | The manufacturer's engine code. |
| TransmissionCode <div><strong>``string``</strong></div> | The manufacturer's transmission code. |
| ExteriorColorCode <div><strong>``string``</strong></div> | The exterior colour code, in the code system of the host's colour tables. |
| InteriorColorCode <div><strong>``string``</strong></div> | The interior colour code, in the code system of the host's colour tables. |
| InteriorTrimCode <div><strong>``string``</strong></div> | The manufacturer's interior trim code, when it says more than the interior colour. |
| Options <div><strong>``Dictionary<string, string>``</strong></div> | The manufacturer's own item names and their texts. An item with an empty text is a flag and is kept. |
| Source <div><strong>``string``</strong></div> | The host's name for where the record comes from. It is shown and never interpreted. |
| RecordedAt <div><strong>``DateTime?``</strong></div> | When the source was read. |
| CompanyHashID <div><strong>``string``</strong></div> | The Company Hash ID from the Identity System. Empty when the record belongs to no company. |
| IsDeleted <div><strong>``bool``</strong></div> | Indicates whether this record has been deleted. |
