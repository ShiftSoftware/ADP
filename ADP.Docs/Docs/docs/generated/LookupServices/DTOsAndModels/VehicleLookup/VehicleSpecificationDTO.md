---
hide:
    - toc
---
Contains the technical specifications for a vehicle — model details, body, engine, transmission, fuel, and colors.

| Property | Summary |
|----------|---------|
| ModelCode <div><strong>``string``</strong></div> | The model code identifying the vehicle model. |
| ModelYear <div><strong>``int?``</strong></div> | The model year of the vehicle. |
| ProductionDate <div><strong>``DateTime?``</strong></div> | The date the vehicle was produced. |
| ModelDescription <div><strong>``string``</strong></div> | A human-readable description of the vehicle model. |
| VariantDescription <div><strong>``string``</strong></div> | A human-readable description of the vehicle variant. |
| Class <div><strong>``string``</strong></div> | The vehicle class (e.g., Sedan, SUV, Truck). |
| BodyType <div><strong>``string``</strong></div> | The body type (e.g., Hatchback, Coupe, Wagon). |
| Engine <div><strong>``string``</strong></div> | The engine description (e.g., displacement, configuration). |
| EngineCode <div><strong>``string``</strong></div> | The vehicle's own engine code, from its manufacturer record. Null unless the host's `ManufacturerRecordOptions.PowertrainCodes` takes it. |
| Cylinders <div><strong>``string``</strong></div> | The number of cylinders in the engine. |
| LightHeavyType <div><strong>``string``</strong></div> | Whether this is a light or heavy vehicle type. |
| Doors <div><strong>``string``</strong></div> | The number of doors. |
| Fuel <div><strong>``string``</strong></div> | The fuel type (e.g., Gasoline, Diesel, Hybrid, Electric). |
| Transmission <div><strong>``string``</strong></div> | The transmission type (e.g., Automatic, Manual, CVT). |
| TransmissionCode <div><strong>``string``</strong></div> | The vehicle's own transmission code, from its manufacturer record. Null unless the host's `ManufacturerRecordOptions.PowertrainCodes` takes it. |
| Side <div><strong>``string``</strong></div> | The steering/driving side (e.g., Left-Hand Drive, Right-Hand Drive). |
| EngineType <div><strong>``string``</strong></div> | The engine type classification. |
| TankCap <div><strong>``string``</strong></div> | The fuel tank capacity. |
| Style <div><strong>``string``</strong></div> | The style or design trim of the vehicle. |
| FuelLiter <div><strong>``int?``</strong></div> | The fuel capacity in liters. |
| ExteriorColor <div><strong>``string``</strong></div> | The resolved exterior color description. |
| InteriorColor <div><strong>``string``</strong></div> | The resolved interior color description. |
