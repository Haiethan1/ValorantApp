/* Riot minimap calibration values per map, from https://valorant-api.com/v1/maps (2027-01-02). Numbers only: no map art is committed. */
(function (root) {
  'use strict';
  const calibration = {
    Abyss: { uuid: '224b0a95-48b9-f703-1bd8-67aca101a61f', xMultiplier: 8.1e-05, yMultiplier: -8.1e-05, xScalarToAdd: 0.5, yScalarToAdd: 0.5 },
    Ascent: { uuid: '7eaecc1b-4337-bbf6-6ab9-04b8f06b3319', xMultiplier: 7e-05, yMultiplier: -7e-05, xScalarToAdd: 0.813895, yScalarToAdd: 0.573242 },
    Bind: { uuid: '2c9d57ec-4431-9c5e-2939-8f9ef6dd5cba', xMultiplier: 5.9e-05, yMultiplier: -5.9e-05, xScalarToAdd: 0.576941, yScalarToAdd: 0.967566 },
    Breeze: { uuid: '2fb9a4fd-47b8-4e7d-a969-74b4046ebd53', xMultiplier: 7e-05, yMultiplier: -7e-05, xScalarToAdd: 0.465123, yScalarToAdd: 0.833078 },
    Corrode: { uuid: '1c18ab1f-420d-0d8b-71d0-77ad3c439115', xMultiplier: 7e-05, yMultiplier: -7e-05, xScalarToAdd: 0.526158, yScalarToAdd: 0.5 },
    Fracture: { uuid: 'b529448b-4d60-346e-e89e-00a4c527a405', xMultiplier: 7.8e-05, yMultiplier: -7.8e-05, xScalarToAdd: 0.556952, yScalarToAdd: 1.155886 },
    Haven: { uuid: '2bee0dc9-4ffe-519b-1cbd-7fbe763a6047', xMultiplier: 7.5e-05, yMultiplier: -7.5e-05, xScalarToAdd: 1.09345, yScalarToAdd: 0.642728 },
    Icebox: { uuid: 'e2ad5c54-4114-a870-9641-8ea21279579a', xMultiplier: 7.2e-05, yMultiplier: -7.2e-05, xScalarToAdd: 0.460214, yScalarToAdd: 0.304687 },
    Lotus: { uuid: '2fe4ed3a-450a-948b-6d6b-e89a78e680a9', xMultiplier: 7.2e-05, yMultiplier: -7.2e-05, xScalarToAdd: 0.454789, yScalarToAdd: 0.917752 },
    Pearl: { uuid: 'fd267378-4d1d-484f-ff52-77821ed10dc2', xMultiplier: 7.8e-05, yMultiplier: -7.8e-05, xScalarToAdd: 0.480469, yScalarToAdd: 0.916016 },
    Split: { uuid: 'd960549e-485c-e861-8d71-aa9d1aed12a2', xMultiplier: 7.8e-05, yMultiplier: -7.8e-05, xScalarToAdd: 0.842188, yScalarToAdd: 0.697578 },
    Summit: { uuid: '756da597-416b-c0f2-f47b-afbdf28670bc', xMultiplier: 7.5e-05, yMultiplier: -7.5e-05, xScalarToAdd: 0.047401, yScalarToAdd: 0.978891 },
    Sunset: { uuid: '92584fbe-486a-b1b2-9faa-39b0f486b498', xMultiplier: 7.8e-05, yMultiplier: -7.8e-05, xScalarToAdd: 0.5, yScalarToAdd: 0.515625 }
  };
  if (typeof module !== 'undefined') module.exports = calibration;
  else root.RoundReplayCalibration = calibration;
})(typeof globalThis !== 'undefined' ? globalThis : this);
