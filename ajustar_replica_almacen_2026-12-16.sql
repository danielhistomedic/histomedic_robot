-- Ejecutar en la sede 100.120.248.35, base histoclin, con la sincronización detenida.
-- Antes de ejecutar, reconfirmar en mirtheda_bahm que las dos existencias
-- siguen ausentes y que el detalle de bitácora 3638773 coincide con la sede.

-- Encolar una sola alta por existencia. Conservar todos los UPDATE pendientes.
INSERT INTO histoclin.his_replica
    (tabla_afectada, tipo_operacion, fecha, id_tabla_afectada, sinc)
SELECT origen.tabla_afectada, 'INSERT', NOW(), origen.id_fila, 1
FROM (
    SELECT 'tb_almacen_existencias_lote' AS tabla_afectada,
           icvealmacenexistenciaslote AS id_fila
    FROM histoclin.tb_almacen_existencias_lote
    WHERE icvealmacenexistenciaslote = 26007

    UNION ALL

    SELECT 'tb_almacen_existencias', icvealmacenexistencias
    FROM histoclin.tb_almacen_existencias
    WHERE icvealmacenexistencias = 10402
) AS origen
WHERE EXISTS (
    SELECT 1
    FROM histoclin.his_replica AS pendiente
    WHERE BINARY pendiente.tabla_afectada = BINARY origen.tabla_afectada
      AND pendiente.id_tabla_afectada = origen.id_fila
      AND pendiente.tipo_operacion = 'UPDATE'
      AND pendiente.sinc = 1
)
AND NOT EXISTS (
    SELECT 1
    FROM histoclin.his_replica AS movimiento
    WHERE BINARY movimiento.tabla_afectada = BINARY origen.tabla_afectada
      AND movimiento.id_tabla_afectada = origen.id_fila
      AND movimiento.tipo_operacion IN ('INSERT', 'DELETE')
      AND movimiento.sinc = 1
);
SELECT ROW_COUNT() AS altas_encoladas;

-- Identificar el movimiento exacto. Con cero o más de un candidato, omitir el cierre.
SET @id_insert_bitacora_3638773 = (
    SELECT CASE WHEN COUNT(*) = 1 THEN MAX(id) ELSE NULL END
    FROM histoclin.his_replica
    WHERE tabla_afectada = 'tb_almacen_bitacora_detalle'
      AND id_tabla_afectada = 3638773
      AND tipo_operacion = 'INSERT'
      AND sinc = 1
);

UPDATE histoclin.his_replica
SET sinc = 0
WHERE id = @id_insert_bitacora_3638773
  AND tabla_afectada = 'tb_almacen_bitacora_detalle'
  AND id_tabla_afectada = 3638773
  AND tipo_operacion = 'INSERT'
  AND sinc = 1;
SELECT ROW_COUNT() AS inserts_bitacora_cerrados;

-- Verificar los movimientos antes de reactivar la sincronización.
SELECT tabla_afectada, id_tabla_afectada, tipo_operacion, sinc, COUNT(*) AS movimientos
FROM histoclin.his_replica
WHERE (tabla_afectada = 'tb_almacen_existencias_lote' AND id_tabla_afectada = 26007)
   OR (tabla_afectada = 'tb_almacen_existencias' AND id_tabla_afectada = 10402)
   OR (tabla_afectada = 'tb_almacen_bitacora_detalle' AND id_tabla_afectada = 3638773)
GROUP BY tabla_afectada, id_tabla_afectada, tipo_operacion, sinc
ORDER BY tabla_afectada, tipo_operacion, sinc;
