# Этот комментарий должен сохраниться при переносе соседней метки.
default ge16_target = "finish"

label start:
    "У развилки."
    menu:
        "По мосту":
            jump crossing
        "На лодке":
            jump crossing
        "Завершить":
            jump finish
