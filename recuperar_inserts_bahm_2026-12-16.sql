-- Sede 100.120.248.35, base histoclin.
-- Conciliación del 16 de diciembre de 2026 con el portal mirtheda_bahm.
-- Ejecutar en la sede con la sincronización detenida, previa autorización.
-- Volver a confirmar en el portal que los IDs listados siguen ausentes.
-- Resultado esperado según la revisión: 1 recepción y 73 partidas.
-- Si un UPDATE ya salió de la cola o hay un INSERT/DELETE pendiente,
-- este script omite el alta. Los UPDATE existentes se conservan.

INSERT INTO histoclin.his_replica
    (tabla_afectada, tipo_operacion, fecha, id_tabla_afectada, sinc)
SELECT 'tb_urg_recepcion', 'INSERT', NOW(), origen.Id, 1
FROM histoclin.tb_urg_recepcion AS origen
WHERE origen.Id = 11822
  AND EXISTS (
      SELECT 1
      FROM histoclin.his_replica AS pendiente
      WHERE pendiente.tabla_afectada = 'tb_urg_recepcion'
        AND pendiente.id_tabla_afectada = origen.Id
        AND pendiente.tipo_operacion = 'UPDATE'
        AND pendiente.sinc = 1
  )
  AND NOT EXISTS (
      SELECT 1
      FROM histoclin.his_replica AS movimiento
      WHERE movimiento.tabla_afectada = 'tb_urg_recepcion'
        AND movimiento.id_tabla_afectada = origen.Id
        AND movimiento.tipo_operacion IN ('INSERT', 'DELETE')
        AND movimiento.sinc = 1
  )
ORDER BY origen.Id;
SELECT ROW_COUNT() AS altas_tb_urg_recepcion;

INSERT INTO histoclin.his_replica
    (tabla_afectada, tipo_operacion, fecha, id_tabla_afectada, sinc)
SELECT 'tb_ticketsec_detalle', 'INSERT', NOW(), origen.icveticketecdetalle, 1
FROM histoclin.tb_ticketsec_detalle AS origen
WHERE origen.icveticketecdetalle IN (
    413986, 414320, 415137, 416882, 416883, 416884, 416885, 416886, 416887,
    416888, 416889, 416890, 416891, 416892, 416893, 416894, 416898, 416909,
    416912, 416913, 416914, 416916, 416917, 416920, 416921, 416923, 416946,
    416979, 416980, 416981, 416982, 416983, 416985, 417191, 417192, 417194,
    417195, 417196, 417197, 417198, 417378, 417379, 417380, 417451, 417452,
    417528, 417531, 417532, 417533, 417536, 417620, 417621, 417622, 417623,
    417624, 417625, 417626, 417659, 417662, 417664, 417673, 417686, 417687,
    417693, 417734, 417735, 417736, 417738, 417739, 417778, 417779, 417791,
    417792
)
  AND EXISTS (
      SELECT 1
      FROM histoclin.his_replica AS pendiente
      WHERE pendiente.tabla_afectada = 'tb_ticketsec_detalle'
        AND pendiente.id_tabla_afectada = origen.icveticketecdetalle
        AND pendiente.tipo_operacion = 'UPDATE'
        AND pendiente.sinc = 1
  )
  AND NOT EXISTS (
      SELECT 1
      FROM histoclin.his_replica AS movimiento
      WHERE movimiento.tabla_afectada = 'tb_ticketsec_detalle'
        AND movimiento.id_tabla_afectada = origen.icveticketecdetalle
        AND movimiento.tipo_operacion IN ('INSERT', 'DELETE')
        AND movimiento.sinc = 1
  )
ORDER BY origen.icveticketecdetalle;
SELECT ROW_COUNT() AS altas_tb_ticketsec_detalle;
