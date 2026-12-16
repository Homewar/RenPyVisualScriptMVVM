label crossing:
    # Вложенный Python должен сохранить форматирование и комментарии.
    python:
        def describe(values):
            return ", ".join(str(value) for value in values)
        description = describe([1, 2])
    "Переход [description]."
    menu:
        "Вернуться":
            jump start
        "Продолжить":
            jump expression ge16_target

label finish:
    "Конец."
    return
