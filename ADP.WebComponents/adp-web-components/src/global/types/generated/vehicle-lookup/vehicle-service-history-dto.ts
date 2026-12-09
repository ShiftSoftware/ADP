import type { VehicleLaborDTO } from './vehicle-labor-dto';
import type { VehiclePartDTO } from './vehicle-part-dto';
export type VehicleServiceHistoryDTO = {
    serviceType: string;
    serviceDate?: string;
    orderOpenDate?: string;
    orderCloseDate?: string;
    mileage?: number;
    companyName: string;
    branchName: string;
    accountNumber: string;
    invoiceNumber: string;
    parentInvoiceNumber: string;
    jobNumber: string;
    laborLines: VehicleLaborDTO[];
    partLines: VehiclePartDTO[];
};