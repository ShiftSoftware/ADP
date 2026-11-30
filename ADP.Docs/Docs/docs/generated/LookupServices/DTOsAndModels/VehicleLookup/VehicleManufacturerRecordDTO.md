---
hide:
    - toc
---
What the manufacturer says about a vehicle, kept apart from the distributor's own record. It is there for
 authorized and unauthorized VINs alike, and it never makes a VIN authorized.

| Property | Summary |
|----------|---------|
| Source <div><strong>``string``</strong></div> | The host's name for where the record comes from. |
| RecordedAt <div><strong>``DateTime?``</strong></div> | When the source was read. |
| Katashiki <div><strong>``string``</strong></div> | The full Katashiki as the manufacturer writes it. |
| CatalogCode <div><strong>``string``</strong></div> | The manufacturer's catalogue the vehicle belongs to. |
| ModelDescription <div><strong>``string``</strong></div> | The manufacturer's own model name. It may be a catalogue family and not a sales name. |
| ProductionDate <div><strong>``DateTime?``</strong></div> | The date the manufacturer gives for the vehicle's production. |
| EngineCode <div><strong>``string``</strong></div> | The manufacturer's engine code. |
| TransmissionCode <div><strong>``string``</strong></div> | The manufacturer's transmission code. |
| ExteriorColor <div><strong>``VehicleManufacturerRecordColorDTO``</strong></div> | The exterior colour: the manufacturer's code and the host's description of it. |
| InteriorColor <div><strong>``VehicleManufacturerRecordColorDTO``</strong></div> | The interior colour: the manufacturer's code and the host's description of it. |
| InteriorTrimCode <div><strong>``string``</strong></div> | The manufacturer's interior trim code, when it says more than the interior colour. |
| Options <div><strong>``List<VehicleManufacturerRecordOptionDTO>``</strong></div> | The manufacturer's own items, in the record's order. An item with an empty value is a flag. |
| UsedFor <div><strong>``List<string>``</strong></div> | The fields of `VehicleLookupDTO.Identifiers` and `VehicleLookupDTO.VehicleSpecification` whose value was taken from this record: `exteriorColor`, `interiorColor`, `productionDate`, `engineCode`, `transmissionCode`. Empty when the host's options take nothing from it. |
