import type { VehicleManufacturerRecordColorDTO } from './vehicle-manufacturer-record-color-dto';
import type { VehicleManufacturerRecordOptionDTO } from './vehicle-manufacturer-record-option-dto';
export type VehicleManufacturerRecordDTO = {
    source: string;
    recordedAt?: string;
    katashiki: string;
    catalogCode: string;
    modelDescription: string;
    productionDate?: string;
    engineCode: string;
    transmissionCode: string;
    exteriorColor: VehicleManufacturerRecordColorDTO;
    interiorColor: VehicleManufacturerRecordColorDTO;
    interiorTrimCode: string;
    options: VehicleManufacturerRecordOptionDTO[];
    usedFor: string[];
};